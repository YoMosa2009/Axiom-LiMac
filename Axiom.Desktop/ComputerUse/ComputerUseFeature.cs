using Axiom.Core.ComputerUse;
using Axiom.Core.ComputerUse.Wayland;
using Axiom.Core.Platform;

namespace Axiom.Desktop.ComputerUse;

/// <summary>Puts @ComputerUse together for this app: the desktop, the windows of a session and speech.</summary>
internal static class ComputerUseFeature
{
    public static IDesktop DesktopOf(PlatformServices platform) =>
        platform.ScreenAndInput as IDesktop ?? new UnavailableDesktop(platform.ScreenAndInput.Status);

    public static ComputerUseAgent CreateAgent(PlatformServices platform)
    {
        IDesktop desktop = DesktopOf(platform);
        return new ComputerUseAgent(desktop, new Views(desktop, new SpokenReplies(platform.Speech)), new SkiaCaptureEncoder());
    }

    private sealed class Views(IDesktop desktop, SpokenReplies speech) : IComputerUseViews
    {
        public IComputerUsePanel CreatePanel() => new SessionPanel(desktop, speech);
        // On Wayland a window cannot be placed over other programs; the desktop itself shows that the screen is shared.
        public IComputerUsePointer CreatePointer() => desktop is WaylandDesktop ? new NoPointer() : new PointerWindow(desktop);
        public IComputerUseGlow? CreateGlow() => desktop is WaylandDesktop ? null : new ScreenGlow(desktop);
    }

    private sealed class NoPointer : IComputerUsePointer
    {
        public bool IsVisible => false;
        public nint Handle => 0;
        public void Show() { }
        public void Hide() { }
        public void Close() { }
        public void PlaceAt(int x, int y) { }
    }
}
