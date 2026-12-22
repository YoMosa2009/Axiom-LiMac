using Malx_AI.Agent;

namespace Axiom.Core.ComputerUse;

/// <summary>ComputerUseScreenCapture.CaptureForAgentAsync of the Windows app: one window for take_screenshot.</summary>
internal sealed class AgentWindowCapture(IDesktop desktop, ICaptureEncoder encoder)
{
    // A capture cannot be cancelled. One that hangs keeps the gate, so that retries cannot pile up.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<AgentScreenshot> CaptureAsync(string? window, int maxWidth, CancellationToken token)
    {
        if (!_gate.Wait(0))
            throw new InvalidOperationException("A previous window capture is still waiting for the target app. Continue with a different verification method.");
        var capture = Task.Run(() =>
        {
            try { return Capture(window, maxWidth); }
            finally { _gate.Release(); }
        });
        _ = capture.ContinueWith(done => { _ = done.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            return await capture.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("The target app did not render a screenshot within 5 seconds. No window was hidden or minimized. Use another verification method.");
        }
    }

    private AgentScreenshot Capture(string? windowQuery, int maxWidth)
    {
        // Wayland, or macOS without the permission: say why, and capture nothing.
        if ((desktop.IsAvailable ? desktop.Prepare() : desktop.Status) is { } refusal)
            return new AgentScreenshot([], 0, 0, refusal, []);

        List<DesktopWindow> windows = desktop.Windows()
            .Where(w => w.Switchable && w.ProcessId != Environment.ProcessId && !DesktopCamera.IsShell(w)).Take(48).ToList();
        List<string> names = windows.Select(w => w.App + ": " + w.Title).ToList();
        string query = (windowQuery ?? string.Empty).Trim();
        DesktopWindow? match;
        if (query.Length == 0)
        {
            // The top external application is the default work window. Never hide Axiom to uncover it.
            match = windows.FirstOrDefault(w => !w.Minimized) ?? windows.FirstOrDefault();
            if (match == null)
                return new AgentScreenshot([], 0, 0, "No external application window is available.", names);
        }
        else
        {
            match = windows.FirstOrDefault(w => w.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || w.App.Contains(query, StringComparison.OrdinalIgnoreCase)
                || w.Names.Any(name => name.Contains(query, StringComparison.OrdinalIgnoreCase)));
            if (match == null)
                return new AgentScreenshot([], 0, 0, "", names);
        }

        if (match.Minimized || desktop.GrabWindow(match) is not { } picture)
            return new AgentScreenshot([], 0, 0,
                $"Window '{match.Title}' could not render a capture (it may be minimized or use an unsupported surface). No window was moved, restored, hidden or minimized.", names);

        int width = Math.Min(picture.Width, maxWidth);
        int height = Math.Max(1, (int)Math.Round(picture.Height * (width / (double)picture.Width)));
        return new AgentScreenshot(encoder.Png(picture, width, height), width, height, $"the window '{match.Title}' ({match.App})", names);
    }
}
