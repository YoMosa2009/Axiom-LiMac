using Malx_AI;

namespace Axiom.Core.Updates;

/// <summary>The update banner and the line in Settings, without any controls: the same steps and words as on Windows.</summary>
internal sealed class UpdateController
{
    private readonly PortInstall _install;
    private readonly Func<Task> _closeApp;
    private readonly UpdateSource? _finalReleases;
    private UpdateCheckResult? _update;

    /// <param name="closeApp">Saves the user's work and closes Axiom, once the new version is ready to take its place.</param>
    /// <param name="finalFeed">For a test copy: Axiom's own releases, so that it moves over to the final version by itself.
    /// That version is not a test copy any more and looks only there.</param>
    public UpdateController(PortInstall install, string feed, bool testBuilds, Func<Task> closeApp, string? finalFeed = null)
    {
        _install = install;
        _closeApp = closeApp;
        UpdateCheckService.Source = new(feed, (json, installed) => PortRelease.Parse(json, installed, install.Runtime, testBuilds), install.Version);
        if (finalFeed != null)
            _finalReleases = new(finalFeed, (json, installed) => PortRelease.Parse(json, installed, install.Runtime, testBuilds: false), install.Version);
    }

    public event Action? Changed;

    public string VersionText => PortRelease.Text(_install.Version);
    public string Status { get; private set; } = "Axiom will check GitHub shortly.";
    public string Title { get; private set; } = string.Empty;
    public string Detail { get; private set; } = string.Empty;
    public string Action { get; private set; } = string.Empty;
    public bool IsBannerOpen { get; private set; }
    public bool IsBusy { get; private set; }
    public bool IsChecking { get; private set; }
    /// <summary>Set instead of installing when the release has nothing for this system, or this copy cannot replace itself.</summary>
    public string? OpenPage { get; private set; }

    public UpdateOutcome? FinishLastUpdate() => PortUpdater.ReportStarted(_install);

    public async Task CheckAsync()
    {
        if (IsChecking || IsBusy)
            return;
        IsChecking = true;
        Show(() => Status = "Checking GitHub for updates…");
        UpdateCheckResult? result = await UpdateCheckService.CheckForUpdateAsync();
        if (_finalReleases != null)
            result = Newest(result, await UpdateCheckService.CheckForUpdateAsync(_finalReleases, default));
        IsChecking = false;
        if (result == null)
            Show(() => Status = "Could not reach GitHub. Axiom will check again next launch.");
        else if (!result.IsNewerVersionAvailable)
            Show(() => { _update = null; IsBannerOpen = false; Status = $"Axiom {VersionText} is up to date."; });
        else
            Offer(result);
    }

    /// <summary>
    /// The final version wins once it is newer than this copy and not older than the newest test build. A final release
    /// without a package for this system does not count, and neither does an answer that never came.
    /// </summary>
    internal static UpdateCheckResult? Newest(UpdateCheckResult? test, UpdateCheckResult? final) =>
        final is { IsNewerVersionAvailable: true, HasPackageAsset: true } && (test is not { IsNewerVersionAvailable: true } || final.LatestVersion >= test.LatestVersion) ? final : test;

    private void Offer(UpdateCheckResult update) => Show(() =>
    {
        _update = update;
        string size = DownloadSize(update);
        string? problem = update.HasPackageAsset ? _install.Problem() : "This release has no package for this system. Open its GitHub page instead.";
        OpenPage = problem == null ? null : update.ReleasePageUrl;
        Status = update.HasPackageAsset ? $"{update.LatestVersionTag} is available{(size.Length > 0 ? " · " + size : string.Empty)}." : $"{update.LatestVersionTag} is available, but the release has no package for this system.";
        Title = $"Axiom {update.LatestVersionTag} is available";
        string install = problem ?? $"Download and install{(size.Length > 0 ? $" ({size})" : string.Empty)}. Chats and settings are preserved.";
        Detail = update.ReleaseSummary.Length == 0 ? install : update.ReleaseSummary + Environment.NewLine + install;
        Action = problem == null ? "Update now" : "Open GitHub";
        IsBannerOpen = true;
    });

    /// <summary>What will be downloaded: the small package where this version has one, otherwise the full one. Empty when unknown.</summary>
    internal static string DownloadSize(UpdateCheckResult update) =>
        UpdateDeltaPackage.FindFor(update) is { SizeBytes: > 0 } delta ? UpdateStoragePaths.FormatBytes(delta.SizeBytes) + ", only what changed"
        : update.PackageSizeBytes > 0 ? UpdateStoragePaths.FormatBytes(update.PackageSizeBytes) : string.Empty;

    public void Dismiss()
    {
        if (!IsBusy)
            Show(() => IsBannerOpen = false);
    }

    /// <summary>Downloads and checks the update, then closes Axiom. The small package first; any problem with it means the full one.</summary>
    public async Task InstallAsync()
    {
        if (_update is not { HasPackageAsset: true } update || IsBusy)
            return;
        IsBusy = true;
        try
        {
            StagedUpdate? staged = null;
            if (UpdateDeltaPackage.FindFor(update) is { } delta)
                try
                {
                    string size = UpdateStoragePaths.FormatBytes(delta.SizeBytes);
                    Say($"Downloading Axiom {update.LatestVersionTag}…", $"Downloading only what changed ({size})…");
                    string file = await UpdateCheckService.DownloadDeltaAsync(update, delta, Percent(size + " (changes only)"), default);
                    Say("Preparing update…", "Verifying every file and staging the new Axiom version.");
                    staged = await PortUpdater.StageDeltaAsync(_install, update, delta, file, default);
                    await BackendLogService.LogEventAsync("UpdateDelta", $"Staged {update.LatestVersionTag} from {delta.Name} ({delta.SizeBytes:N0} bytes) instead of the full package ({update.PackageSizeBytes:N0} bytes).");
                }
                catch (Exception ex)
                {
                    await BackendLogService.LogEventAsync("UpdateDelta", $"Delta update not used ({ex.Message}); downloading the full package.");
                }
            if (staged == null)
            {
                Say($"Downloading Axiom {update.LatestVersionTag}…", "Starting secure download…");
                string file = await UpdateCheckService.DownloadPackageAsync(update, Percent(UpdateStoragePaths.FormatBytes(update.PackageSizeBytes) + " total"), default);
                Say("Preparing update…", "Verifying and staging the new Axiom files.");
                staged = await PortUpdater.StageFullAsync(_install, update, file, default);
            }
            Say("Restarting to update", "Saving your work. Axiom will close and reopen automatically—do not relaunch it manually.");
            PortUpdater.Launch(_install, staged);
            await _closeApp();
        }
        catch (Exception ex)
        {
            await BackendLogService.LogErrorAsync("UpdateDownload", ex);
            Show(() =>
            {
                IsBusy = false;
                Title = "The update was not installed";
                Detail = ex.Message + " Nothing was changed.";
                Action = "Try again";
            });
        }
    }

    private Progress<double> Percent(string size) => new(percent =>
    {
        if (IsBusy && Title.StartsWith("Downloading", StringComparison.Ordinal))
            Show(() => Detail = $"{percent:F0}% downloaded · {size}");
    });

    private void Say(string title, string detail) => Show(() => (Title, Detail) = (title, detail));

    private void Show(Action change)
    {
        change();
        Changed?.Invoke();
    }
}
