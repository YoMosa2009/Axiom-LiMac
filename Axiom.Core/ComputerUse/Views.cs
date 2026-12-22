using Malx_AI.ComputerUse;

namespace Axiom.Core.ComputerUse;

/// <summary>The session panel. All members are used on the UI thread; its events are raised there.</summary>
public interface IComputerUsePanel
{
    /// <summary>Sets the Ask first / Autopilot switch.</summary>
    ComputerUseMode Mode { set; }
    event Action<ComputerUseMode>? ModeChanged;
    event Action<string>? UserMessageSubmitted;
    event Action? StopRequested;

    bool IsVisible { get; }
    /// <summary>The system's own window handle (X11 window id, NSWindow pointer), or 0.</summary>
    nint Handle { get; }
    void Show();
    void Hide();
    void Close();

    /// <summary>Spoken replies are on; the session then waits for a next task after finishing one.</summary>
    bool VoiceMode { get; }
    void Say(string text);

    void SetStatus(string status);
    void AppendUserMessage(string text);
    void AppendLog(string line);
    void BeginWait(string label);
    void EndWait();
    void AppendThought(string text);
    void AppendReply(string text);
    void AppendAction(string label, string detail);
    Task<bool> RequestPermissionAsync(string explanation);
    Task<bool> RequestRecoveryAsync(string reason, CancellationToken token);
    void ClearPermission();
}

/// <summary>Axiom's own pointer on the screen, which clicks pass through.</summary>
public interface IComputerUsePointer
{
    bool IsVisible { get; }
    nint Handle { get; }
    void Show();
    void Hide();
    void Close();
    /// <summary>Puts the tip at this point, in the desktop's units.</summary>
    void PlaceAt(int x, int y);
}

/// <summary>The glow around the screen being worked on. It must never be in a screenshot or take a click.</summary>
public interface IComputerUseGlow
{
    void Cover(int x, int y, int width, int height);
    void HideForCapture();
    void ShowAfterCapture();
    void Close();
}

public interface IComputerUseViews
{
    IComputerUsePanel CreatePanel();
    IComputerUsePointer CreatePointer();
    /// <summary>Null where a glow cannot be shown without getting in the way.</summary>
    IComputerUseGlow? CreateGlow();
}

public interface ICaptureEncoder
{
    /// <summary>The picture scaled to this size, with the coordinate grid drawn on it, as JPEG.</summary>
    byte[] Encode(Picture picture, int width, int height, long quality);

    /// <summary>The picture scaled to this size as PNG, without the grid.</summary>
    byte[] Png(Picture picture, int width, int height);
}

/// <summary>Where the yellow coordinate guides go, as in the Windows app.</summary>
public static class CoordinateGuides
{
    public readonly record struct Label(int X, int Y, string Text);
    public sealed record Layout(IReadOnlyList<int> Columns, IReadOnlyList<int> Rows, int LineBottom, IReadOnlyList<Label> Labels);

    public static Layout For(int width, int height)
    {
        int stepX = width >= 1600 ? 200 : 100, stepY = height >= 1000 ? 200 : 100, bottom = Math.Max(0, height - 80);
        var columns = new List<int>();
        var rows = new List<int>();
        var labels = new List<Label>
        {
            new(4, 4, "0,0 image"),
            new(Math.Max(0, width - 110), 4, $"x={width - 1}"),
            new(4, Math.Max(4, bottom - 18), $"y={height - 1}"),
        };
        for (int x = stepX; x < width; x += stepX)
        {
            columns.Add(x);
            if (x < width - 40)
                labels.Add(new(x + 2, 4, x.ToString()));
        }
        for (int y = stepY; y < bottom; y += stepY)
        {
            rows.Add(y);
            if (y < bottom - 18)
                labels.Add(new(4, y + 2, y.ToString()));
        }
        return new Layout(columns, rows, bottom, labels);
    }
}
