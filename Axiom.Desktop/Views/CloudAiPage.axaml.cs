using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Axiom.Core;
using Malx_AI;

namespace Axiom.Desktop.Views;

/// <summary>Settings › Cloud AI: the Axiom Cloud account, the OpenRouter key with its daily usage, and the user's own server.</summary>
public sealed partial class CloudAiPage : UserControl
{
    private readonly OpenRouterUsageRefreshThrottle _throttle = new(TimeSpan.FromSeconds(60));
    private AppSession? _session;
    private DateTimeOffset? _fetchedAt;
    private CancellationTokenSource? _fetching;
    private double _remaining;

    public CloudAiPage() => InitializeComponent();

    public event Action? UsageRequested;

    internal Control EmailInput => AxiomCloud.EmailBox;
    internal Control KeyInput => KeyBox;
    internal Control AddressInput => UrlBox;

    internal void Attach(AppSession session)
    {
        _session = session;
        AxiomCloud.Attach(session);
        AxiomCloud.UsageRequested += () => UsageRequested?.Invoke();
        SaveKeyButton.Click += (_, _) => _ = SaveKeyAsync();
        ClearKeyButton.Click += async (_, _) =>
        {
            KeyBox.Text = KeyStatus.Text = string.Empty;
            ResetUsage();
            await session.SaveOpenRouterKeyAsync(string.Empty);
            Show();
        };
        SaveServerButton.Click += (_, _) => _ = SaveServerAsync();
        ClearServerButton.Click += async (_, _) =>
        {
            UrlBox.Text = ModelBox.Text = ServerKeyBox.Text = ServerStatus.Text = string.Empty;
            await session.SaveCustomEndpointAsync(string.Empty, string.Empty, string.Empty);
            Show();
        };
        RefreshUsageButton.Click += (_, _) => _ = LoadUsageAsync();
        UsageTrack.SizeChanged += (_, _) => ShowFill();
        session.ModelChanged += () =>
        {
            if (IsEffectivelyVisible)
                Show();
        };
        session.Cloud.TokenUsageRecorded += usage => Dispatcher.UIThread.Post(() => _ = AfterReplyAsync());
        DispatcherTimer.Run(() =>
        {
            if (IsEffectivelyVisible)
                EnsureUsage();
            return true;
        }, TimeSpan.FromSeconds(30));
    }

    public void Load()
    {
        if (_session == null)
            return;
        KeyBox.Text = _session.OpenRouterKey;
        UrlBox.Text = _session.Settings.Get(SettingsStore.CustomEndpointUrlSetting);
        ModelBox.Text = _session.Settings.Get(SettingsStore.CustomEndpointModelSetting);
        ServerKeyBox.Text = _session.ServerKey;
        KeyStatus.Text = ServerStatus.Text = string.Empty;
        Show();
        EnsureUsage();
    }

    private void Show()
    {
        AppSession session = _session!;
        KeyStorageNote.Text = session.Platform.Secrets.Status;
        UsagePanel.IsVisible = session.Cloud.HasValidKey;
        ModelName.Text = session.Cloud.ResolveModelLabel(session.Engine.ModelId);
        ModelDescription.Text = session.Cloud.DescribeModelSelection(session.Engine.ModelId);
    }

    private async Task SaveKeyAsync()
    {
        AppSession session = _session!;
        ResetUsage();
        SaveKeyButton.IsEnabled = false;
        SetStatus(KeyStatus, "Testing", "DarkSecondaryBrush");
        Task<bool> saving = session.SaveOpenRouterKeyAsync(KeyBox.Text ?? string.Empty);
        Show();
        try
        {
            bool valid = await saving;
            SetStatus(KeyStatus, valid ? "Valid" : OpenRouterKeyUsage.FailureText(session.Cloud.LastTestFailureReason),
                valid ? "SuccessBrush" : "DangerBrush");
        }
        catch (Exception ex)
        {
            SetStatus(KeyStatus, "Test failed, check logs", "DangerBrush");
            _ = BackendLogService.LogErrorAsync("CloudAiPage.SaveKey", ex);
        }
        finally
        {
            SaveKeyButton.IsEnabled = true;
            Show();
            EnsureUsage();
        }
    }

    private async Task SaveServerAsync()
    {
        AppSession session = _session!;
        SaveServerButton.IsEnabled = false;
        SetStatus(ServerStatus, "Testing", "DarkSecondaryBrush");
        bool works = false;
        try
        {
            works = await session.SaveCustomEndpointAsync(UrlBox.Text ?? string.Empty, ModelBox.Text ?? string.Empty, ServerKeyBox.Text ?? string.Empty);
        }
        catch (Exception ex)
        {
            _ = BackendLogService.LogErrorAsync("CloudAiPage.SaveServer", ex);
        }
        finally
        {
            SaveServerButton.IsEnabled = true;
        }
        Show();
        // Said here too: the note about the key store stands by the other key, above.
        string unkept = session.ServerKey.Length > 0 && !session.Platform.Secrets.IsPersistent ? " " + session.Platform.Secrets.Status : string.Empty;
        if (!works)
        {
            SetStatus(ServerStatus, "Could not reach endpoint, check URL/key/model." + unkept, "DangerBrush");
            return;
        }
        // Say whether the context window came from the server or from the fallback.
        int window = session.Cloud.CustomEndpointResolvedContextWindowTokens;
        bool advertised = session.Cloud.CustomEndpointContextWindowIsAdvertised;
        string vision = session.Cloud.CustomEndpointResolvedSupportsImageInput ? "vision" : "text only";
        SetStatus(ServerStatus, advertised
            ? $"Valid — {window:N0} token context reported by server, {vision}"
            : $"Valid — server did not report a context window; using {window:N0}, {vision}", advertised ? "SuccessBrush" : "WarningBrush");
        if (unkept.Length > 0)
            SetStatus(ServerStatus, ServerStatus.Text + "." + unkept, "WarningBrush");
    }

    private static void SetStatus(TextBlock status, string text, string brush)
    {
        status.Text = text;
        status[!TextBlock.ForegroundProperty] = status.GetResourceObservable(brush).ToBinding();
    }

    // ── Daily usage ────────────────────────────────────────────────────────

    private void EnsureUsage()
    {
        if (_session!.Cloud.HasValidKey && _fetching == null && !OpenRouterKeyUsage.IsFresh(_fetchedAt, DateTimeOffset.UtcNow))
            _ = LoadUsageAsync();
    }

    private async Task AfterReplyAsync()
    {
        if (!_throttle.TryBegin(DateTime.UtcNow, _session!.Cloud.HasValidKey))
            return;
        try { await LoadUsageAsync(); }
        finally { _throttle.Complete(); }
    }

    private async Task LoadUsageAsync()
    {
        if (!_session!.Cloud.HasValidKey || _fetching != null)
            return;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _fetching = cancellation;
        RefreshUsageButton.IsEnabled = false;
        UsageText.Text = "Checking usage…";
        UsageHint.IsVisible = false;
        _remaining = 0;
        ShowFill();
        OpenRouterKeyInfo info;
        try
        {
            info = await _session.Cloud.FetchKeyInfoAsync(cancellation.Token);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"OpenRouter usage refresh error: {ex.GetType().Name}");
            info = new(0, 0, false);
        }
        // Clearing or replacing the key makes an older answer void.
        if (_fetching != cancellation)
            return;
        _fetching = null;
        RefreshUsageButton.IsEnabled = true;
        ShowUsage(info);
    }

    internal void ShowUsage(OpenRouterKeyInfo info)
    {
        _remaining = OpenRouterKeyUsage.RemainingPercent(info);
        UsageText.Text = OpenRouterKeyUsage.Label(info);
        _fetchedAt = info.FetchSucceeded && info.HasDailyRequestUsage ? DateTimeOffset.UtcNow : null;
        UsageHint.IsVisible = true;
        SetStatus(UsageHint, OpenRouterKeyUsage.Hint(info, _fetchedAt), OpenRouterKeyUsage.IsExhausted(info) ? "WarningBrush" : "DarkSecondaryBrush");
        AutomationProperties.SetHelpText(UsageTrack, UsageText.Text + ". " + UsageHint.Text);
        ShowFill();
    }

    private void ResetUsage()
    {
        _fetching?.Cancel();
        _fetching = null;
        _fetchedAt = null;
        _remaining = 0;
        UsageText.Text = "No usage data yet";
        UsageHint.IsVisible = false;
        RefreshUsageButton.IsEnabled = true;
        ShowFill();
    }

    private void ShowFill() => UsageFill.Width = Math.Max(0, UsageTrack.Bounds.Width - 4) * (Math.Clamp(_remaining, 0, 100) / 100);
}
