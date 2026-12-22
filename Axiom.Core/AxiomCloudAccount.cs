using System.Net;
using System.Text.Json;
using Axiom.Core.Platform;
using Malx_AI;

namespace Axiom.Core;

/// <summary>What the Usage page shows. A fill below zero means that no amount is known.</summary>
internal sealed record AxiomUsageView(string? Notice, string SessionReset, string SessionPercent, double SessionFill,
    string WeekReset, string WeekPercent, double WeekFill, string Footer);

/// <summary>
/// The Axiom Cloud account: sign-in by email code, recovery key, free trial, checkout, and the subscription's state.
/// The rules and texts of the Windows app's MainWindow.Subscription.cs, without its controls. The session token is kept
/// in the system's key store only. Used from the interface thread.
/// </summary>
internal sealed class AxiomCloudAccount(OpenRouterChatService chat, SettingsStore settings, ISecretStore secrets, Uri? endpoint)
{
    public const string SessionSecretName = "axiom_account_session";
    public const string UseSetting = "use_axiom_account_endpoint";
    private const string SignInText = "Sign in with your email to subscribe or restore an existing Axiom Cloud plan.";
    private const string PacingText = "3-hour session and weekly limits help stretch your monthly DeepSeek 4.1F-1017 subscription.";

    private readonly OpenRouterChatService _billing = new();
    private AxiomDesktopSession? _session;
    private string? _pendingRecoveryKey;
    private Task _saving = Task.CompletedTask;
    private DateTimeOffset _lastSync = DateTimeOffset.MinValue;
    private int _refreshVersion;
    private bool _syncing, _awaitingCheckout, _statusKnown;

    /// <summary>Raised after anything shown changed.</summary>
    public event Action? Changed;

    /// <summary>True while a reply or a Workplace run is under way: the account must not change under it.</summary>
    public Func<bool> IsBusy { get; set; } = () => false;
    public Func<string> SelectedModel { get; init; } = () => string.Empty;
    public Action<string> SelectModel { get; init; } = _ => { };
    /// <summary>Opens a link in the browser; false when that failed.</summary>
    public Func<string, bool> OpenLink { get; init; } = _ => false;
    /// <summary>False when the clipboard could not take the text.</summary>
    public Func<string, Task<bool>> CopyText { get; set; } = _ => Task.FromResult(false);
    public Func<string?> MachineId { get; init; } = HardwareProbes.MachineId;

    // ── What the page shows ────────────────────────────────────────────

    public bool IsAvailable => endpoint != null;
    public bool SignedIn => _session != null;
    public string Email => _session?.Email ?? string.Empty;
    public bool IsWorking { get; private set; }
    public bool IsRecovering { get; private set; }
    /// <summary>True while chats go to Axiom Cloud with this account.</summary>
    public bool InUse { get; private set; }
    public string Message { get; private set; } = SignInText;
    public AxiomSubscriptionStatus? Status { get; private set; }
    public string SubscriptionText { get; private set; } = string.Empty;

    /// <summary>A paid plan or an active free trial: either can carry requests.</summary>
    public bool HasAllowance => Status is { } status && Usable(status);
    public bool HasPaidPlan => HasAllowance && !OnTrial(Status!);
    public bool ShowsEndpointToggle => SignedIn && (HasAllowance || InUse);
    public string EndpointToggleText => InUse ? "Using Axiom Cloud (click to switch off)" : "Use Axiom Cloud";
    public bool ShowsRecoveryKey => SignedIn && (HasAllowance || _pendingRecoveryKey != null);
    public string RecoveryKeyText => _pendingRecoveryKey == null ? "Recovery key" : "Retry copying key";
    public bool HasUncopiedRecoveryKey => _pendingRecoveryKey != null;
    public bool ShowsTrial => SignedIn && Status is { } status && !Usable(status) && status.Trial is { Offered: true, Eligible: true };
    public string TrialText => $"Start free trial ({Dollars(Status?.Trial?.AllowanceMicros ?? 0)})";
    public bool ShowsManage => HasPaidPlan || Is(Status, "payment_failed");
    public bool ShowsRefresh { get; private set; }

    private static bool Is(AxiomSubscriptionStatus? status, string billing) => string.Equals(status?.BillingStatus, billing, StringComparison.OrdinalIgnoreCase);
    private static bool Usable(AxiomSubscriptionStatus status) => status.Balance.AllowanceMicros > 0 && !Is(status, "revoked");
    private static bool OnTrial(AxiomSubscriptionStatus status) => status.Trial?.Active == true || Is(status, "trial");
    private static string Dollars(long micros) => FormattableString.Invariant($"${micros / 1_000_000m:0.00}");
    private static string Day(DateTimeOffset date) => $"{date.ToLocalTime():MMM d, yyyy}";

    private OpenRouterChatService Transport => _session != null ? _billing : chat;

    // ── Signing in and out ─────────────────────────────────────────────

    /// <summary>Takes up the session of the last start. Its subscription is asked for with <see cref="RefreshAsync"/>.</summary>
    public async Task RestoreAsync()
    {
        if (endpoint == null)
            return;
        string? stored = await Task.Run(() => secrets.Load(SessionSecretName));
        if (_session != null) // Signed in while the key store was still locked.
            return;
        _session = Read(stored, endpoint);
        if (_session is { } session)
        {
            Message = $"Signed in as {session.Email}";
            _billing.SetManagedEndpoint(endpoint.AbsoluteUri, session.Token);
            if (settings.Get(UseSetting) == "1")
                Use(true);
        }
        Changed?.Invoke();
    }

    private static AxiomDesktopSession? Read(string? stored, Uri endpoint)
    {
        if (string.IsNullOrEmpty(stored))
            return null;
        try
        {
            var account = JsonSerializer.Deserialize<StoredAxiomAccount>(stored);
            return account is { Session: not null } && account.Endpoint == endpoint.AbsoluteUri && account.Session.ExpiresAt > DateTimeOffset.UtcNow
                ? account.Session : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public Task SendCodeAsync(string email) => RunAsync(async client => Say(await client.RequestCodeAsync(email.Trim()) switch
    {
        HttpStatusCode.Accepted => "Check your inbox for the sign-in code. It expires in 15 minutes.",
        HttpStatusCode.BadRequest => "Enter a valid email address.",
        HttpStatusCode.TooManyRequests => "Too many sign-in requests. Try again in a minute.",
        _ => "Email delivery is unavailable. Try again shortly."
    }));

    /// <summary>Signs in, or recovers the account when that form is open.</summary>
    public async Task ConfirmAsync(string email, string code, string recoveryKey)
    {
        if (!CanChange() || endpoint == null)
            return;
        bool recovery = IsRecovering;
        await RunAsync(async client =>
        {
            AxiomDesktopSession? session = recovery
                ? await client.RecoverAsync(email.Trim(), code.Trim(), recoveryKey.Trim())
                : await client.SignInAsync(email.Trim(), code.Trim());
            if (session == null)
            {
                Say(recovery
                    ? "Recovery failed. Use your saved key and verify a new email that isn’t in use by another Axiom account."
                    : "That code is invalid or expired. Request a new code.");
                return;
            }
            IsRecovering = false;
            _session = session;
            Save(session);
            _billing.SetManagedEndpoint(endpoint.AbsoluteUri, session.Token);
            if (InUse)
                chat.SetManagedEndpoint(endpoint.AbsoluteUri, session.Token);
            Say(recovery
                ? $"Account recovered as {session.Email}. Copy a new recovery key and save it privately."
                : $"Signed in as {session.Email}");
            await RefreshAsync();
        });
    }

    public void ToggleRecovery()
    {
        IsRecovering = !IsRecovering;
        Say(IsRecovering ? "Enter your new email and request a code, then enter that code and your saved recovery key." : SignInText);
    }

    /// <summary>Issues a recovery key and copies it. The caller has said before that it replaces an earlier one.</summary>
    public async Task CopyRecoveryKeyAsync()
    {
        if (_session is not { } session)
            return;
        await RunAsync(async client =>
        {
            _pendingRecoveryKey ??= await client.IssueRecoveryKeyAsync(session.Token);
            if (_pendingRecoveryKey == null)
            {
                Say("Sign out and sign in again to create a recovery key.");
                return;
            }
            if (await CopyText(_pendingRecoveryKey))
            {
                _pendingRecoveryKey = null;
                Say("Recovery key copied. Save it privately. It can be used once.");
            }
            else
            {
                Say("The clipboard is busy. Retry copying this recovery key.");
            }
        });
    }

    public async Task SignOutAsync()
    {
        if (!CanChange() || _session is not { } session)
            return;
        Forget(SignInText);
        await RunAsync(client => client.SignOutAsync(session.Token));
        await RefreshAsync();
    }

    private void Forget(string message)
    {
        _session = null;
        Status = null;
        _statusKnown = false;
        _pendingRecoveryKey = null;
        ShowsRefresh = _awaitingCheckout = false;
        _billing.SetManagedEndpoint(string.Empty, string.Empty);
        Save(null);
        settings.Set(UseSetting, string.Empty);
        if (InUse)
            Use(false);
        Say(message);
    }

    /// <summary>Done when the key store holds the last change. It can ask the user to unlock it, so never on the interface thread.</summary>
    public Task Saved => _saving;

    private void Save(AxiomDesktopSession? session)
    {
        string value = session == null ? string.Empty : JsonSerializer.Serialize(new StoredAxiomAccount(endpoint!.AbsoluteUri, session));
        _saving = _saving.ContinueWith(_ => { secrets.Save(SessionSecretName, value); }, TaskScheduler.Default);
    }

    private bool CanChange()
    {
        if (!IsBusy())
            return true;
        Say("Wait for the current reply or Workplace run to finish before switching accounts.");
        return false;
    }

    private void Say(string message)
    {
        Message = message;
        Changed?.Invoke();
    }

    private async Task RunAsync(Func<AxiomAccountClient, Task> action)
    {
        if (endpoint == null || IsWorking)
            return;
        IsWorking = true;
        Changed?.Invoke();
        try
        {
            await action(new AxiomAccountClient(endpoint));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            Message = "Axiom couldn’t complete the account request. Try again shortly.";
        }
        finally
        {
            IsWorking = false;
            Changed?.Invoke();
        }
    }

    // ── Using the account for chats ────────────────────────────────────

    public void ToggleUse()
    {
        if (_session == null || !CanChange())
            return;
        settings.Set(UseSetting, InUse ? "0" : "1");
        Use(!InUse);
        Changed?.Invoke();
    }

    private void Use(bool enabled)
    {
        InUse = enabled && _session != null;
        if (InUse)
        {
            chat.SetManagedEndpoint(endpoint!.AbsoluteUri, _session!.Token);
            SelectModel(OpenRouterChatService.AxiomManagedModelId);
            return;
        }
        chat.SetManagedEndpoint(string.Empty, string.Empty);
        if (chat.IsManagedEndpointModel(SelectedModel()))
            SelectModel(!chat.HasValidKey && chat.HasValidCustomEndpoint ? OpenRouterChatService.CustomEndpointModelId : OpenRouterChatService.DefaultModelId);
    }

    // ── The subscription ───────────────────────────────────────────────

    public async Task RefreshAsync()
    {
        int version = ++_refreshVersion;
        AxiomSubscriptionReadResult read = await Transport.ReadAxiomSubscriptionDetailedAsync();
        if (version != _refreshVersion)
            return;
        if (read.Unauthorized)
        {
            if (_session != null || InUse)
                Forget("Your Axiom session expired or was signed out elsewhere. Sign in again.");
            Status = null;
            Changed?.Invoke();
            return;
        }

        AxiomSubscriptionStatus? status = read.Status;
        if (status != null && _session != null && status.Balance.AllowanceMicros <= 0 && !Is(status, "revoked")
            && !_syncing && DateTimeOffset.UtcNow - _lastSync >= TimeSpan.FromSeconds(45))
        {
            _lastSync = DateTimeOffset.UtcNow;
            _syncing = true;
            try
            {
                if (await _billing.SynchronizeAxiomSubscriptionAsync())
                {
                    AxiomSubscriptionReadResult synced = await _billing.ReadAxiomSubscriptionDetailedAsync();
                    if (version != _refreshVersion)
                        return;
                    status = synced.Status ?? status;
                }
            }
            finally
            {
                _syncing = false;
            }
        }

        Status = status;
        _statusKnown = true;
        if (status != null)
        {
            if (HasPaidPlan)
                _awaitingCheckout = false;
            if (HasAllowance && _session != null && !InUse && settings.Get(UseSetting) != "0" && !chat.HasValidKey && !IsBusy())
            {
                settings.Set(UseSetting, "1");
                Use(true);
            }
            ShowsRefresh = _awaitingCheckout || Is(status, "payment_failed") || Is(status, "revoked");
            SubscriptionText = Describe(status);
        }
        Changed?.Invoke();
    }

    private static string Describe(AxiomSubscriptionStatus status)
    {
        bool failed = Is(status, "payment_failed"), allowance = Usable(status), trial = allowance && OnTrial(status), paid = allowance && !trial;
        if (Is(status, "revoked"))
            return "Subscription access revoked due to refund or dispute.";
        if (trial)
            return status.Balance.AvailableMicros <= 0
                ? "Your free trial credit is used up. Subscribe to keep using Axiom Cloud."
                : $"Free trial · {Dollars(status.Balance.AvailableMicros)} of {Dollars(status.Balance.AllowanceMicros)} left"
                    + (status.Trial?.EndsAt is { } end ? $" · Ends {Day(end)}" : string.Empty);
        if (!allowance && status.Trial is { Offered: true, Eligible: true } offer)
            return $"Try Axiom Cloud free: {Dollars(offer.AllowanceMicros)} of DeepSeek 4.1F-1017, no card needed. Or subscribe for $9/month.";
        string balance = $"{Dollars(status.Balance.AvailableMicros)} of inference available"
            + (status.RenewsAt is { } renews ? (Is(status, "canceled") ? " · Cancels " : " · Period ends ") + Day(renews) : string.Empty);
        if (failed)
            return paid ? $"Payment failed — update your card in Manage billing · {balance}"
                : "Payment failed — update your card in Manage billing or start checkout again.";
        return paid ? balance
            : status.Sandbox ? "Test plan · $9/month · $5.25 included inference"
            : "$9/month · $5.25 included DeepSeek 4.1F-1017 inference · Cancel anytime";
    }

    public async Task StartTrialAsync()
    {
        if (_session == null || IsWorking || !CanChange())
            return;
        string? device = AxiomTrialDevice.ComputeKey(await Task.Run(MachineId)) ?? AxiomTrialDevice.ComputeKey(settings.Get("diagnostics_install_id"));
        if (device == null)
        {
            SubscriptionText = "Axiom couldn’t identify this computer for the free trial.";
            Changed?.Invoke();
            return;
        }
        await BillingAsync(async () =>
        {
            AxiomTrialStartResult result = await Transport.StartAxiomTrialAsync(device);
            _ = BackendLogService.LogEventAsync("AxiomTrial",
                result.Granted ? "Granted" : $"Refused Status:{result.StatusCode?.ToString() ?? "timeout"} Code:{result.ErrorCode ?? "none"}");
            if (!result.Granted)
            {
                SubscriptionText = result.ErrorCode switch
                {
                    "trial_already_used" => "This account already used its free trial. Subscribe to keep using Axiom Cloud.",
                    "trial_email_used" => "A free trial was already used with this email address.",
                    "trial_device_used" => "A free trial was already used on this computer.",
                    "trial_not_needed" => "This account already has a plan. Click Refresh billing.",
                    "trial_daily_limit" => "Today’s free trials are all taken. Try again tomorrow.",
                    "trial_budget_exhausted" or "trial_unavailable" => "Free trials are paused right now. You can still subscribe.",
                    _ when result.StatusCode is null => "Timed out contacting Axiom Cloud. Check your connection and try again.",
                    _ => "Axiom couldn’t start the free trial. Try again shortly."
                };
                return;
            }
            // The user asked for the trial, so chats go to Axiom Cloud right away.
            settings.Set(UseSetting, "1");
            Use(true);
            await RefreshAsync();
        });
    }

    /// <summary>Checkout, or the page to manage the subscription, in the browser. Only Stripe's own addresses are opened.</summary>
    public Task OpenBillingAsync(bool portal) => BillingAsync(async () =>
    {
        bool sandbox = Status?.Sandbox ?? true;
        AxiomSubscriptionLinkResult result = await Transport.CreateAxiomSubscriptionLinkDetailedAsync(portal);
        if (result.Url is not { } link)
        {
            _ = BackendLogService.LogEventAsync(portal ? "AxiomBillingPortal" : "AxiomCheckout",
                $"Failed Status:{result.StatusCode?.ToString() ?? "timeout"} Code:{result.ErrorCode ?? "none"} Msg:{result.ErrorMessage ?? "none"}");
            SubscriptionText = result.ErrorCode switch
            {
                "founding_seats_full" => "Axiom Cloud's current Founding batch is temporarily full. Check back shortly.",
                _ when result.StatusCode == HttpStatusCode.Conflict => "This account already has an active subscription. Click Refresh billing.",
                _ when result.StatusCode is null => "Timed out contacting Axiom Cloud. Check your connection and try again.",
                _ => sandbox ? "Stripe couldn’t open this sandbox session." : "Stripe couldn’t open Checkout right now. Try again shortly."
            };
            ShowsRefresh |= result.StatusCode == HttpStatusCode.Conflict;
            return;
        }
        if (!OpenLink(link.AbsoluteUri))
        {
            SubscriptionText = "Axiom couldn’t open the browser.";
            return;
        }
        if (portal)
            return;
        ShowsRefresh = _awaitingCheckout = true;
        SubscriptionText = sandbox
            ? "Complete test checkout in your browser — Axiom will activate automatically when you return."
            : "Complete Checkout in your browser — Axiom will activate your plan automatically when you return.";
    });

    public Task RefreshBillingAsync() => BillingAsync(async () =>
    {
        if (await Transport.SynchronizeAxiomSubscriptionAsync())
            await RefreshAsync();
        else
            SubscriptionText = "The gateway couldn’t verify payment. Try again shortly.";
    });

    private async Task BillingAsync(Func<Task> action)
    {
        if (IsWorking)
            return;
        IsWorking = true;
        Changed?.Invoke();
        try
        {
            await action();
        }
        finally
        {
            IsWorking = false;
            Changed?.Invoke();
        }
    }

    /// <summary>When the window comes back to the front: after a checkout, or once the period has ended, asks for the new state.</summary>
    public async Task SyncOnReturnAsync()
    {
        bool renewed = Status?.RenewsAt is { } renews && DateTimeOffset.UtcNow >= renews;
        if (_session == null || _syncing || (!_awaitingCheckout && !renewed) || DateTimeOffset.UtcNow - _lastSync < TimeSpan.FromSeconds(10))
            return;
        _lastSync = DateTimeOffset.UtcNow;
        _syncing = true;
        try
        {
            if (await Transport.SynchronizeAxiomSubscriptionAsync())
                await RefreshAsync();
        }
        finally
        {
            _syncing = false;
        }
    }

    // ── The Usage page ─────────────────────────────────────────────────

    public AxiomUsageView Usage
    {
        get
        {
            const string starts = "Starts with your first message", weekly = "Resets every 7 days";
            AxiomUsageView Without(string? notice, string percent) => new(notice, starts, percent, -1, weekly, percent, -1, PacingText);
            if (_session == null)
                return Without("Sign in to your Axiom account in Settings → Cloud AI to view DeepSeek 4.1F-1017 usage.", "Not active");
            if (Status is not { } status) // Unknown is not 0%, which would read as a fresh allowance.
                return Without(_statusKnown ? "Could not load subscription usage right now. Try refreshing shortly." : null, "Unknown");
            if (!Usable(status))
                return Without(Is(status, "revoked") ? "Subscription allowance was revoked following a refund or dispute."
                    : status.Trial is { Offered: true, Eligible: true } ? "Start your free trial in Settings → Cloud AI to try DeepSeek 4.1F-1017."
                    : status.Sandbox ? "Start the $9/month test plan in Settings → Cloud AI to activate DeepSeek 4.1F-1017 usage."
                    : "Subscribe for $9/month in Settings → Cloud AI to activate DeepSeek 4.1F-1017 usage.", "Not active");

            AxiomSubscriptionUsageWindow session = status.Usage?.Session ?? new(0, 0, 0, false, null, 3), week = status.Usage?.Week ?? new(0, 0, 0, false, null);
            string left = Dollars(status.Balance.AvailableMicros);
            string note = OnTrial(status)
                ? $"{left} of free trial credit left" + (status.RenewsAt is { } ends ? $" · Ends {Day(ends)}" : string.Empty)
                : $"{left} remaining this period" + (status.RenewsAt is { } renews ? $" · Renews {Day(renews)}" : string.Empty);
            return new(null,
                session.Active && session.ResetsAt is { } reset ? ResetText(reset - DateTimeOffset.UtcNow) : starts, PercentText(session), Fill(session),
                week.ResetsAt is { } weekReset ? $"Resets {weekReset.ToLocalTime():dddd h:mm tt}" : weekly, PercentText(week), Fill(week),
                $"DeepSeek 4.1F-1017 pacing ({note}). Current session resets after 3 hours; weekly usage resets to 0% at the end of each week.");
        }
    }

    private static double Fill(AxiomSubscriptionUsageWindow window) => window.UsedMicros <= 0 ? 0 : Math.Clamp(window.UsedPercent, 0, 100);

    private static string PercentText(AxiomSubscriptionUsageWindow window) => window.UsedMicros <= 0 ? "0% used"
        : window.UsedPercent < 1 ? "<1% used" : $"{(int)Math.Clamp(Math.Round(window.UsedPercent), 1, 100)}% used";

    internal static string ResetText(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
            return "Starts with your first message";
        int total = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)), hours = total / 60, minutes = total % 60;
        return hours == 0 ? $"Resets in {minutes} min" : minutes == 0 ? $"Resets in {hours} hr" : $"Resets in {hours} hr {minutes} min";
    }
}
