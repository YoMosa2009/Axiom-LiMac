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
