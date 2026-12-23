using System.Diagnostics;
using Malx_AI.ComputerUse;

namespace Axiom.Core.ComputerUse;

/// <summary>
/// ComputerUseNativeInput of the Windows app over a desktop. Every click, scroll and key is checked here by
/// <see cref="DesktopGuard"/> against what would really receive it.
/// </summary>
internal sealed class DesktopInput(IDesktop desktop)
{
    private static void Allow(string? refusal)
    {
        if (refusal != null)
            throw new ComputerUseRefusedException(refusal);
    }

    private void AllowAt(int x, int y)
    {
        Allow(desktop.Refusal(pointer: true));
        Allow(desktop.RefusalAt(x, y));
        Allow(DesktopGuard.Window(desktop.WindowAt(x, y)));
    }

    private static InvalidOperationException NotAccepted(string what) => new($"The system did not accept the {what}.");

    public bool Activate(nint window)
        => desktop.Windows().FirstOrDefault(w => w.Id == window) is { } target && desktop.Activate(target);

    public void Click(int x, int y, MouseButton button = MouseButton.Left, int times = 1)
    {
        AllowAt(x, y);
        desktop.MoveCursor(x, y);
        Thread.Sleep(40);
        AllowAt(x, y); // The movement itself can open something there.
        for (int i = 0; i < times; i++)
        {
            if (i > 0)
                Thread.Sleep(70);
            if (!desktop.Button(button, true))
                throw NotAccepted("click");
            Thread.Sleep(35);
            desktop.Button(button, false);
        }
    }

    /// <summary>A click on a desktop that <see cref="IDesktop.PressesByName"/>.</summary>
    public void Press(DesktopWindow window, ScreenControl control)
    {
        DesktopWindow? front = desktop.FrontWindow();
        Allow(DesktopGuard.Window(front));
        if (front!.Id != window.Id || front.ProcessId != window.ProcessId)
            throw new ComputerUseRefusedException("Another window came to the front, so nothing was pressed.");
        Allow(desktop.PressByName(control));
    }

    public async Task SmoothMoveAsync(int fromX, int fromY, int toX, int toY, Action<int, int>? onStep, CancellationToken token)
    {
        int steps = Math.Clamp(Math.Max(Math.Abs(toX - fromX), Math.Abs(toY - fromY)) / 18, 6, 28);
        for (int i = 1; i <= steps; i++)
        {
            token.ThrowIfCancellationRequested();
            double eased = 1 - Math.Pow(1 - i / (double)steps, 3);
            int x = fromX + (int)Math.Round((toX - fromX) * eased), y = fromY + (int)Math.Round((toY - fromY) * eased);
            desktop.MoveCursor(x, y);
            onStep?.Invoke(x, y);
            await Task.Delay(12, token).ConfigureAwait(false);
        }
        desktop.MoveCursor(toX, toY);
        onStep?.Invoke(toX, toY);
    }

    public async Task<bool> DragAsync(IReadOnlyList<(int X, int Y)> points, Action<int, int>? onStep, CancellationToken token)
    {
        if (points == null || points.Count < 2)
            return false;
        IReadOnlyList<(int X, int Y)> path = ComputerUseStrokeGeometry.Interpolate(points, 6);
        if (path.Count < 2)
            return false;
        // The whole path, before the button goes down: what is dropped on a terminal is typed into it.
        foreach ((int x, int y) in path)
        {
            token.ThrowIfCancellationRequested();
            AllowAt(x, y);
        }
        int delay = path.Count > 320 ? 3 : 7;
        desktop.MoveCursor(path[0].X, path[0].Y);
        onStep?.Invoke(path[0].X, path[0].Y);
        await Task.Delay(90, token).ConfigureAwait(false);
        AllowAt(path[0].X, path[0].Y);
        if (!desktop.Button(MouseButton.Left, true))
            return false;
        bool sent = true;
        try
        {
            await Task.Delay(110, token).ConfigureAwait(false);
            for (int i = 1; i < path.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                sent &= desktop.MoveCursor(path[i].X, path[i].Y, buttonHeld: true);
                onStep?.Invoke(path[i].X, path[i].Y);
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            await Task.Delay(90, token).ConfigureAwait(false);
        }
        finally
        {
            desktop.Button(MouseButton.Left, false);
        }
        return sent;
    }

    public void Scroll(int dx, int dy)
    {
        (int x, int y) = desktop.Cursor();
        AllowAt(x, y);
        desktop.Wheel(dx, dy);
    }

    public void Zoom(int steps)
    {
        (int x, int y) = desktop.Cursor();
        AllowAt(x, y);
        Allow(desktop.Refusal(pointer: false));
        string modifier = desktop.IsMac ? Keys.Meta : Keys.Ctrl;
        desktop.Key(modifier, true);
        try { desktop.Wheel(0, steps == 0 ? 1 : Math.Clamp(steps, -6, 6)); }
        finally { desktop.Key(modifier, false); }
    }

    private DesktopWindow Keyboard(bool onlyMovesFocus = false)
    {
        Allow(desktop.Refusal(pointer: false));
        DesktopWindow? front = desktop.FrontWindow();
        Allow(DesktopGuard.Window(front));
        Allow(DesktopGuard.Typing(front, desktop.Focus(front!), onlyMovesFocus));
        return front!;
    }

    public void Press(string? combo)
    {
        List<string> keys = Keys.Parse(combo);
        if (keys.Count == 0)
            return;
        if (desktop.IsMac)
            keys = keys is [Keys.Alt, Keys.Tab] ? [Keys.Meta, Keys.Tab] : Keys.ForMac(keys);
        Allow(DesktopGuard.Combination(keys, desktop.IsMac));
        bool movesFocus = keys[^1] is Keys.Tab or Keys.Escape && keys.All(key => key is Keys.Tab or Keys.Escape or Keys.Shift or Keys.Alt || desktop.IsMac && key == Keys.Meta);
        Keyboard(movesFocus);
        var down = new Stack<string>();
        try
        {
            foreach (string key in keys)
            {
                if (!desktop.Key(key, true))
                    throw NotAccepted($"key {key}");
                down.Push(key);
            }
        }
        finally
        {
            while (down.Count > 0)
                desktop.Key(down.Pop(), false);
        }
    }

    public async Task TypeAsync(string text, CancellationToken token)
    {
        if (string.IsNullOrEmpty(text))
            return;
        DesktopWindow target = Keyboard();
        Allow(desktop.TypingRefusal(text));
        int typed = 0, ready = 0;
        foreach (System.Text.Rune rune in text.EnumerateRunes())
        {
            token.ThrowIfCancellationRequested();
            if (typed >= ready)
                ready = typed + desktop.PrepareTyping(text[typed..]);
            // A window that takes the keyboard while typing runs (a password prompt, a terminal) gets nothing.
            if (desktop.FrontWindow() is not { } now || now.Id != target.Id || now.ProcessId != target.ProcessId)
                throw new ComputerUseRefusedException($"Another window took the keyboard, so typing stopped after {typed} of {text.Length} character(s).");
            int value = rune.Value == '\r' ? '\n' : rune.Value;
            if (!desktop.TypeCharacter(value))
                throw NotAccepted($"character after {typed} of {text.Length}");
            typed += rune.Utf16SequenceLength;
            await Task.Delay(12, token).ConfigureAwait(false);
            // Enter and Tab move the keyboard elsewhere in the window.
            if (value is '\n' or '\t' && typed < text.Length)
                target = Keyboard();
        }
    }

    public async Task OpenAsync(string name, CancellationToken token)
    {
        string query = (name ?? "").Trim();
        if (query.Length == 0)
            return;
        Allow(DesktopGuard.Open(new InstalledApp(query, "", [])));
        InstalledApp app = AppCatalog.Find(query, desktop.Apps())
            ?? throw new InvalidOperationException($"No installed app is called \"{query}\".");
        Allow(DesktopGuard.Open(app));
        if (!desktop.Launch(app))
            throw new InvalidOperationException($"{app.Name} could not be started.");

        var clock = Stopwatch.StartNew();
        await Task.Delay(700, token).ConfigureAwait(false);
        while (clock.ElapsedMilliseconds < 2500)
        {
            if (desktop.Windows().FirstOrDefault(w => w.ProcessId != Environment.ProcessId
                    && (ComputerUseApplicationVerification.Matches(app.Name, w.App + " " + w.Title) || ComputerUseApplicationVerification.Matches(query, w.App + " " + w.Title))) is { } window)
            {
                desktop.Activate(window);
                return;
            }
            await Task.Delay(250, token).ConfigureAwait(false);
        }
    }
}
