using System.Runtime.InteropServices;
using Malx_AI.ComputerUse;

namespace Axiom.Core.ComputerUse;

/// <summary>ComputerUseScreenCapture of the Windows app over a desktop: the same choice of window and the same answers.</summary>
internal sealed class DesktopCamera(IDesktop desktop, ICaptureEncoder encoder)
{
    // The desktop itself is not a work application.
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "gnome-shell", "plasmashell", "xfdesktop", "xfce4-panel", "lxqt-panel", "lxpanel", "mate-panel", "pcmanfm-desktop", "nemo-desktop",
        "dock", "window server", "notificationcenter",
    };

    internal static bool IsShell(DesktopWindow window) => window.Names.Append(window.App).Any(Shells.Contains);

    /// <summary><paramref name="details"/> off skips the controls, when only the picture is compared.</summary>
    public ComputerUseCapture Capture(int detailLevel, string application, bool details = true)
    {
        int level = ComputerUseImageGeometry.ClampDetailLevel(detailLevel);
        IReadOnlyList<DesktopWindow> windows = desktop.Windows();
        List<string> visible = windows.Where(w => !w.Minimized).Select(w => $"{w.App}: {w.Title}").Take(64).ToList();
        DesktopWindow? front = desktop.FrontWindow();
        DesktopWindow? target = front;
        bool hostInFront = front?.ProcessId == Environment.ProcessId;
        bool wanted = !string.IsNullOrWhiteSpace(application);
        DesktopWindow? preferred = wanted
            ? windows.FirstOrDefault(w => w.ProcessId != Environment.ProcessId && w.Switchable && w.App.Equals(application, StringComparison.OrdinalIgnoreCase))
            : null;
        string? note = null;

        if (preferred != null)
        {
            hostInFront = preferred.Id != front?.Id;
            target = preferred;
            if (preferred.Minimized)
                (target, note) = (null, $"Previous work application '{application}' is minimized. Use open to restore that application before sending input.");
        }
        else if (wanted)
            (target, note) = (null, $"Previous work application '{application}' is not available. Restore/open the intended application before sending input.");
        else if (desktop.GrabsWindows && (hostInFront || front == null || IsShell(front)))
        {
            if (windows.FirstOrDefault(w => !w.Minimized && w.Switchable && w.ProcessId != Environment.ProcessId && !IsShell(w)) is { } top)
                target = top;
            else if (hostInFront)
                (target, note) = (null, "No external application is open");
        }

        Area screen = desktop.MonitorOf(target ?? front);
        if (screen.Width <= 0 || screen.Height <= 0)
            throw new InvalidOperationException("The screen could not be read.");

        Picture source;
        // Where no window can be pictured alone, the screen as it is (Axiom's windows are hidden by then) is the picture.
        if (desktop.GrabsWindows && (hostInFront || note != null))
        {
            source = new Picture(screen.Width, screen.Height, new byte[screen.Width * screen.Height * 4]);
            if (target != null)
            {
                if (desktop.GrabWindow(target) is { } window)
                    Paste(window, source, target.Bounds.X - screen.X, target.Bounds.Y - screen.Y);
                else
                    (target, note) = (null, $"The work application '{target.App}' could not be captured while Axiom is in front. Use open to bring it to the front before sending input.");
            }
        }
        else
            source = desktop.Grab(screen) ?? throw new InvalidOperationException(desktop.IsMac
                ? "The screen could not be read. Check that Axiom is allowed under Screen Recording."
                : "The screen could not be read.");

        var (width, height) = ComputerUseImageGeometry.GetSizeForDetailLevel(screen.Width, screen.Height, level);
        IReadOnlyList<ScreenControl> controls = details && target != null && target.ProcessId != Environment.ProcessId ? desktop.Controls(target) : [];
        string title = note ?? target?.Title ?? "";
        return new ComputerUseCapture
        {
            JpegBytes = encoder.Encode(source, width, height, ComputerUseImageGeometry.JpegQualityForDetailLevel(level)),
            ScreenX = screen.X,
            ScreenY = screen.Y,
            ScreenWidth = screen.Width,
            ScreenHeight = screen.Height,
            ImageWidth = width,
            ImageHeight = height,
            DetailLevel = level,
            TargetWindowHandle = target?.Id ?? 0,
            ForegroundWindowTitle = title,
            VisibleWindows = visible,
            // "unknown" is in the shared list of processes that are never a launched application.
            ForegroundProcessName = target == null ? "" : IsShell(target) ? "unknown" : target.App,
            UiTargets = ComputerUseImageGeometry.ScaleTargets(desktop.PressesByName ? ControlCatalog.NamedTargets(controls) : ControlCatalog.Targets(controls, screen), screen.Width, screen.Height, width, height),
            Regions = ComputerUseImageGeometry.SelectRegions(ControlCatalog.Regions(controls, screen, target?.Bounds ?? default), screen.Width, screen.Height, width, height),
            BrowserState = details && target != null ? ControlCatalog.Browser(target.Title, controls) : null,
        };
    }

    private static void Paste(Picture window, Picture screen, int left, int top)
    {
        int fromX = Math.Max(0, -left), width = Math.Min(window.Width, screen.Width - left) - fromX;
        for (int y = Math.Max(0, -top); y < window.Height && y + top < screen.Height && width > 0; y++)
            Buffer.BlockCopy(window.Bgra, (y * window.Width + fromX) * 4, screen.Bgra, ((y + top) * screen.Width + left + fromX) * 4, width * 4);
    }

    /// <summary>The raw pixels of an area at full resolution; null when unknown, never "unchanged".</summary>
    public int[]? Region(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 8_000_000 || desktop.Grab(new Area(x, y, width, height)) is not { } picture)
            return null;
        return MemoryMarshal.Cast<byte, int>(picture.Bgra).ToArray();
    }
}
