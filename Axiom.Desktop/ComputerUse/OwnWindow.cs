using Avalonia.Controls;
using Avalonia.Platform;

namespace Axiom.Desktop.ComputerUse;

internal static class OwnWindow
{
    /// <summary>The X11 window id or the NSWindow of one of Axiom's windows; 0 before it exists.</summary>
    public static nint Handle(Window window) => window.TryGetPlatformHandle() switch
    {
        IMacOSTopLevelPlatformHandle mac => mac.NSWindow,
        { } handle => handle.Handle,
        null => 0,
    };

    /// <summary>Keeps one of Axiom's own windows out of the pictures the model gets, where the system can do that.</summary>
    public static void HideFromCapture(Axiom.Core.ComputerUse.IDesktop desktop, nint handle)
    {
#if DEV_SCRIPT
        // Test builds only: otherwise no picture of a test run could show these windows.
        if (Environment.GetEnvironmentVariable("AXIOM_DEV_SHOW_OVERLAYS") == "1")
            return;
#endif
        desktop.ExcludeFromCapture(handle);
    }

    /// <summary>A borderless window on top of everything that never asks for the keyboard.</summary>
    public static void Overlay(Window window)
    {
        window.WindowDecorations = WindowDecorations.None;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Topmost = true;
        window.CanResize = false;
        window.Focusable = false;
        window.IsHitTestVisible = false;
        window.TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        window.Background = Avalonia.Media.Brushes.Transparent;
    }
}
