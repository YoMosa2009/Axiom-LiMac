using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Malx_AI.ComputerUse;

namespace Malx_AI.Agent;

/// <summary>
/// The agent's browser_control on pages that load in the background, so the user's screen does not change.
/// </summary>
/// <param name="approve">Asks the user about one action, described in words.</param>
/// <param name="asksForEveryClick">Manual approval is on.</param>
/// <param name="openForUser">Opens an address in the user's own browser, when no browser can run in the background.</param>
internal sealed class AgentBackgroundBrowser(Func<string, CancellationToken, Task<bool>> approve, Func<bool> asksForEveryClick, Func<string, AgentToolResult> openForUser)
{
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    private readonly HeadlessBrowserSession _browser = new();
    private HeadlessBrowserSession.PageSnapshot? _page;
    private Timer? _idleTimer;
    private ConfinedPageServer? _localPages;

    /// <summary>The last page went to the user's own browser instead.</summary>
    public bool ShownToUser { get; set; }

    public bool HasPage => _browser.HasPage;

    /// <summary>Ends the browser now; the next open starts a new one.</summary>
    public async Task CloseAsync()
    {
        _page = null;
        await _browser.DisposeAsync();
        _localPages?.Dispose();
        _localPages = null;
    }

    /// <param name="scope">Linux and macOS: the folder limit a local page is held to.</param>
    public async Task<AgentToolResult> OpenAsync(string rawUrl, CancellationToken token, AgentScope? scope = null)
    {
        string url = BrowserControlService.NormalizeHttpUrl(rawUrl);
        if (string.IsNullOrWhiteSpace(url))
            url = BrowserControlService.LocalPageUrl(rawUrl) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url))
            return AgentToolResult.Fail("A valid http:// or https:// URL, or the path of a local .html/.htm/.svg/.pdf file, is required for browser_control action 'open'.");
        bool confined = scope != null && url.StartsWith("file:", StringComparison.Ordinal) && ConfinedFiles.Needed(scope);
        if (confined && !scope!.Allows(new Uri(url).LocalPath))
            return AgentToolResult.Fail("The page is outside the selected local project scope.");
        if (HeadlessBrowserSession.FindBrowser() == null)
        {
            // No Chromium browser to run in the background: fall back to the visible browser.
            AgentToolResult opened = openForUser(url);
            if (OperatingSystem.IsWindows())
                return opened;
            const string missing = "No Edge, Chrome, Chromium or Brave browser was found, so no page can load in the background. ";
            return opened.Succeeded ? opened with { Output = missing + opened.Output } : opened with { Error = missing + opened.Error };
        }

        try
        {
            ShownToUser = false;
            _localPages?.Dispose();
            _browser.LocalPages = _localPages = confined ? new ConfinedPageServer(scope!) : null;
            _page = await _browser.OpenAsync(_localPages?.Address(new Uri(url)) ?? url, token);
            KeepOpen();
            return AgentToolResult.Ok(HeadlessBrowserSession.Describe(_page, includeText: true, maxTextChars: 4000)
                + "\n\nThe page is open in Axiom's background browser; the user's screen did not change. "
                + "Use inspect/click/fill with a target_id, read_page (no url) for the full text, or take_screenshot (no arguments) to see it.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AgentToolResult.Fail($"Could not open {url} in the background browser: {ex.Message}");
        }
    }

    public async Task<AgentToolResult> DescribePageAsync(bool includeText, CancellationToken token)
    {
        try
        {
            _page = await _browser.SnapshotAsync(token);
            KeepOpen();
            return AgentToolResult.Ok(HeadlessBrowserSession.Describe(_page, includeText, includeText ? 7000 : 0));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AgentToolResult.Fail("The background browser page could not be read: " + ex.Message);
        }
    }

    public async Task<AgentToolResult> ActAsync(string action, string targetId, string text, CancellationToken token)
    {
        if (!_browser.HasPage)
            return AgentToolResult.Fail("No page is open. Use browser_control open with a URL first; it loads in the background without changing the user's screen.");
        if (action == "inspect")
            return await DescribePageAsync(includeText: false, token);

        HeadlessBrowserSession.Control? target = _page?.Controls.FirstOrDefault(c => c.Id == targetId.Trim());
        if (target == null)
            return AgentToolResult.Fail("Inspect the page first and use a target_id from that result.");
        if (action == "fill" && (target.Kind != "field" || text.Length is 0 or > 2000 || text.Any(char.IsControl)))
            return AgentToolResult.Fail("Fill requires a text field and a single line of up to 2000 characters.");
        if (action == "click" && target.Kind == "field")
            return AgentToolResult.Fail("This is a text field; use fill.");

        var safety = ComputerUseSafety.Evaluate(new ComputerUseAction { Summary = target.Name, Text = text }, null);
        if (safety.Dangerous)
            return AgentToolResult.Fail(safety.Reason);
        BrowserActionRisk.Level risk = BrowserActionRisk.Classify(target.Name);
        if (risk == BrowserActionRisk.Level.Blocked)
            return AgentToolResult.Fail(BrowserActionRisk.BlockedMessage);

        // The background browser has its own empty profile: no logins, cookies or accounts of
        // the user's, so a click there cannot act as them. In Auto mode only an irreversible-
        // looking control (submit, buy, delete...) asks; Manual mode asks for every button.
        // The first live run (2026-11-26) sat 13 minutes on an approval for a counter button.
        bool needsApproval = risk == BrowserActionRisk.Level.Irreversible
            || (asksForEveryClick() && target.Kind == "click");
        if (needsApproval)
        {
            string detail = $"{action} “{target.Name}” on “{_page?.Title}” (background browser)"
                + (action == "fill" ? $"\nText: {text}" : "")
                + (risk == BrowserActionRisk.Level.Irreversible ? "\n" + BrowserActionRisk.IrreversibleWarning : "");
            if (!await approve(detail, token))
                return AgentToolResult.Fail("The user declined this browser action.");
        }

        try
        {
            KeepOpen();
            if (action == "fill")
            {
                bool filled = await _browser.FillAsync(target.Id, text, token);
                return filled
                    ? AgentToolResult.Ok("Field value set and verified. The form was not submitted.")
                    : AgentToolResult.Fail("The page did not accept the text in that field. Inspect the page again.");
            }

            HeadlessBrowserSession.PageSnapshot? before = _page;
            string outcome = await _browser.ClickAsync(target.Id, token);
            if (outcome == "missing")
            {
                _page = null;
                return AgentToolResult.Fail("That control is no longer on the page. Inspect the page again.");
            }

            // Say what the click changed, so the model does not need another request just to
            // inspect. The fresh snapshot also renumbers the ids, which stay valid for the next click.
            try
            {
                _page = await _browser.SnapshotAsync(token);
                return AgentToolResult.Ok($"Clicked “{target.Name}”.\n" + HeadlessBrowserSession.DescribeChange(before, _page));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                _page = null;
                return AgentToolResult.Ok(outcome == "navigated"
                    ? $"Clicked “{target.Name}”. The page changed to {_browser.CurrentUrl}. Inspect or read_page to see it."
                    : $"Clicked “{target.Name}”. Inspect the page to see the result.");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AgentToolResult.Fail("The background browser action failed: " + ex.Message);
        }
    }

    /// <summary>
    /// take_screenshot with no url while a background page is open shows that page as it is
    /// now. Returns null to let the normal capture run (a url, or a named window).
    /// </summary>
    public async Task<AgentToolResult?> TryScreenshotAsync(AgentToolCall call, CancellationToken token)
    {
        if (ShownToUser || !_browser.HasPage)
            return null;
        // A url that is the page already open means "show me that page now". The second
        // live run (2026-11-26) passed it, got a fresh render showing 0, and had to explain
        // that its two clicks were not in the picture.
        string requestedUrl = call.Arg("url").Trim();
        if (requestedUrl.Length > 0 && !IsOpenPage(requestedUrl))
            return null;
        string window = call.Arg("window").Trim().ToLowerInvariant();
        bool meansBrowser = window.Length == 0
            || new[] { "browser", "edge", "chrome", "brave", "page", "web" }.Any(window.Contains)
            || (_page?.Title is { Length: > 0 } title && title.Contains(window, StringComparison.OrdinalIgnoreCase));
        if (!meansBrowser)
            return null;

        try
        {
            AgentScreenshot shot = await _browser.ScreenshotAsync(token);
            KeepOpen();
            string folder = Path.Combine(AppDataPaths.Root, "WorkplaceCaptures");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"screenshot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
            await File.WriteAllBytesAsync(path, shot.PngBytes, token);
            string dataUrl = "data:image/png;base64," + Convert.ToBase64String(shot.PngBytes);
            return AgentToolResult.Ok(
                $"Captured screenshot of {shot.Description} ({shot.Width}x{shot.Height}) saved to {path}. Inspect the attached image closely.",
                dataUrl, path);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AgentToolResult.Fail("The background browser screenshot failed: " + ex.Message);
        }
    }

    private bool IsOpenPage(string requested)
    {
        string? current = _browser.CurrentUrl;
        if (string.IsNullOrWhiteSpace(current))
            return false;
        string normalized = BrowserControlService.NormalizeHttpUrl(requested);
        if (normalized.Length == 0)
            normalized = BrowserControlService.LocalPageUrl(requested) ?? requested;
        return Uri.TryCreate(normalized, UriKind.Absolute, out Uri? a)
            && Uri.TryCreate(current, UriKind.Absolute, out Uri? b)
            && Uri.Compare(a, b, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
    }

    /// <summary>Closes the background browser after ten quiet minutes.</summary>
    private void KeepOpen()
    {
        _idleTimer ??= new Timer(_ =>
        {
            if (DateTime.UtcNow - _browser.LastUsedUtc >= IdleLimit)
            {
                _page = null;
                _ = _browser.DisposeAsync().AsTask();
            }
        });
        _idleTimer.Change(IdleLimit + TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
    }
}
