using Avalonia.Platform;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>
/// The engine's own blocking for the Canvas web view, under the page's policy and sandbox: a content rule that blocks
/// every load, no WebRTC, a proxy that leads nowhere (preconnect and DNS prefetch do not ask the content rules) and no
/// way to send the app a message. Every part must be installed, or the Canvas shows the source only.
/// </summary>
internal static partial class CanvasGuard
{
    /// <summary>Everything is blocked except what a page carries inside itself.</summary>
    private const string Rules = """
        [{"trigger":{"url-filter":".*"},"action":{"type":"block"}},
         {"trigger":{"url-filter":"^data:"},"action":{"type":"ignore-previous-rules"}},
         {"trigger":{"url-filter":"^blob:"},"action":{"type":"ignore-previous-rules"}},
         {"trigger":{"url-filter":"^about:"},"action":{"type":"ignore-previous-rules"}}]
        """;

    private const string RuleName = "axiom-canvas-block-all";

    /// <summary>Returns null when every layer is in place, otherwise why not, in words for the user.</summary>
    public static async Task<string?> InstallAsync(IPlatformHandle? handle)
    {
        try
        {
            return handle switch
            {
#if DEV_SCRIPT
                _ when Environment.GetEnvironmentVariable("AXIOM_DEV_CANVAS_UNGUARDED") == "1" => null,
#endif
                ILinuxWpePlatformHandle wpe when OperatingSystem.IsLinux() => await InstallLinuxAsync(wpe.WebKitWebView, wpe: true),
                IGtkWebViewPlatformHandle gtk when OperatingSystem.IsLinux() => await InstallLinuxAsync(gtk.WebKitWebView, wpe: false),
                IAppleWKWebViewPlatformHandle apple when OperatingSystem.IsMacOS() => await InstallMacAsync(apple.WKWebView),
                _ => "this system's web view is not one Axiom can lock down",
            };
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("CanvasGuard", ex);
            return "the web view's blocking could not be set up (" + ex.Message + ")";
        }
    }
}
