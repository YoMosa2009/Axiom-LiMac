using Axiom.Core.ComputerUse;
using Malx_AI.Agent;

namespace Axiom.Core.Workplace;

/// <summary>What the agent sees and uses outside its own background page: other windows and the user's browser.</summary>
internal sealed partial class AgentWorkspace
{
    private IDesktop _desktop = new UnavailableDesktop("Screenshot capture is not available in this session.");
    private LiveBrowserSession? _liveBrowser;
    private AgentWindowCapture? _windowCapture;

    /// <summary>The system's windows and controls, and what makes a PNG of one.</summary>
    internal void UseDesktop(IDesktop desktop, ICaptureEncoder encoder)
    {
        _desktop = desktop;
        _liveBrowser = new LiveBrowserSession(desktop);
        _windowCapture = new AgentWindowCapture(desktop, encoder);
    }

    /// <summary>Ends the hidden browser. As on Windows it stays for the next message until it was idle for 10 minutes.</summary>
    public Task CloseBrowserAsync() => _browser.CloseAsync();

    private Task<AgentScreenshot> CaptureWindowAsync(string window, int maxWidth, CancellationToken token) =>
        _windowCapture is { } capture ? capture.CaptureAsync(window, maxWidth, token)
            : Task.FromResult(new AgentScreenshot([], 0, 0, _desktop.Status, []));

    private async Task<AgentToolResult> UseLiveBrowserAsync(string action, string target, string text, CancellationToken token)
    {
        if (_liveBrowser is not { } live)
            return AgentToolResult.Fail(_desktop.Status);
        try
        {
            return action == "inspect" ? await live.InspectAsync(token).ConfigureAwait(false)
                : await live.ActAsync(action, target, text, ApproveBrowserActionAsync, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return AgentToolResult.Fail("The visible browser changed or its accessibility controls are unavailable. Inspect the page again.");
        }
    }

    public async Task AttachMarkedScreenshotAsync(string path)
    {
        if ((await AttachAsync([path])).Count == 0)
            AddLog("system", $"Marked-up screenshot attached: {Path.GetFileName(path)}");
    }

    /// <summary>A file: page is held to the folder limit also when the user's own browser shows it: the agent can look at it there.</summary>
    private AgentToolResult? RefuseOutsidePage(string url)
    {
        AgentScope scope = BuildScope();
        return ConfinedFiles.Needed(scope) && BrowserControlService.NormalizeHttpUrl(url).Length == 0
            && BrowserControlService.LocalPageUrl(url) is { } file && !scope.Allows(new Uri(file).LocalPath)
            ? AgentToolResult.Fail("The page is outside the selected local project scope.")
            : null;
    }
}
