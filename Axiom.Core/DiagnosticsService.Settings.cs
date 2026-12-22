using Axiom.Core;

namespace Malx_AI;

/// <summary>Where this build keeps the diagnostics preference. The app sets <see cref="Settings"/> before Start.</summary>
internal static partial class DiagnosticsService
{
    public static SettingsStore? Settings { get; set; }

    private static void WithSettings(Action<Func<string, string>, Action<string, string>> use)
    {
        if (Settings is { } settings)
            use(settings.Get, settings.Set);
    }
}
