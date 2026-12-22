using Axiom.Core.ComputerUse;
using Axiom.Core.Platform;

namespace Axiom.Desktop.ComputerUse;

/// <summary>Puts @ComputerUse together for this app: the desktop, the windows of a session and speech.</summary>
internal static class ComputerUseFeature
{
    public static ComputerUseAgent CreateAgent(PlatformServices platform)
    {
        IDesktop desktop = platform.ScreenAndInput as IDesktop ?? new UnavailableDesktop(platform.ScreenAndInput.Status);
        return new ComputerUseAgent(desktop, new Views(desktop, new SpokenReplies(platform.Speech)), new SkiaCaptureEncoder());
    }

    private sealed class Views(IDesktop desktop, SpokenReplies speech) : IComputerUseViews
    {
        public IComputerUsePanel CreatePanel() => new SessionPanel(desktop, speech);
        public IComputerUsePointer CreatePointer() => new PointerWindow(desktop);
        public IComputerUseGlow? CreateGlow() => new ScreenGlow(desktop);
    }
}
