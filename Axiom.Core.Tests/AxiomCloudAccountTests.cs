using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Axiom.Core.Platform;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>The Axiom Cloud account against a gateway on this computer. No real account, checkout or payment.</summary>
public sealed class AxiomCloudAccountTests : IDisposable
{
    private const string Mail = "test@example.com";
    private readonly string _folder = Directory.CreateTempSubdirectory("axiom-account").FullName;
    private readonly FakeGateway _gateway = new();
    private readonly OpenRouterChatService _chat = new();
    private readonly MemorySecretStore _secrets = new("Test.");
    private readonly SettingsStore _settings;
    private readonly List<string> _opened = [], _copied = [];
    private string _model = OpenRouterChatService.DefaultModelId;
    private bool _busy, _copyWorks = true;

    public AxiomCloudAccountTests() => _settings = new SettingsStore(Path.Combine(_folder, "axiom_data.db"), _secrets);

    public void Dispose()
    {
        _gateway.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private AxiomCloudAccount NewAccount(bool configured = true) => new(_chat, _settings, _secrets, configured ? AxiomAccountClient.ParseEndpoint(_gateway.Url) : null)
    {
        IsBusy = () => _busy,
        SelectedModel = () => _model,
        SelectModel = id => _model = id,
        OpenLink = url => { _opened.Add(url); return true; },
        CopyText = text => { if (_copyWorks) _copied.Add(text); return Task.FromResult(_copyWorks); },
        MachineId = () => "0123456789ABCDEF0123456789ABCDEF"
    };

    private async Task<AxiomCloudAccount> SignInAsync()
    {
        AxiomCloudAccount account = NewAccount();
        await account.ConfirmAsync(Mail, FakeGateway.Code, string.Empty);
        await account.Saved;
        Assert.True(account.SignedIn);
        return account;
    }

    [Fact]
    public async Task WithoutAGatewayNothingIsOffered()
    {
        AxiomCloudAccount account = NewAccount(configured: false);
        await account.RestoreAsync();
        await account.SendCodeAsync(Mail);
        await account.ConfirmAsync(Mail, FakeGateway.Code, string.Empty);
        Assert.False(account.IsAvailable);
        Assert.False(account.SignedIn);
        Assert.Empty(_gateway.Requests);
    }

    [Theory]
    [InlineData(202, "Check your inbox")]
    [InlineData(400, "valid email address")]
    [InlineData(429, "Too many sign-in requests")]
    [InlineData(503, "Email delivery is unavailable")]
    public async Task AskingForACodeSaysHowItWent(int status, string text)
    {
        _gateway.CodeStatus = status;
        AxiomCloudAccount account = NewAccount();
        await account.SendCodeAsync(" " + Mail + " ");
        Assert.Contains(text, account.Message);
        Assert.Equal(Mail, _gateway.Bodies.Single()["email"]!.GetValue<string>());
        Assert.False(account.IsWorking);
    }

    [Fact]
    public async Task TheSessionIsKeptInTheKeyStoreOnlyAndComesBack()
    {
        AxiomCloudAccount account = await SignInAsync();
        Assert.Equal("Signed in as " + Mail, account.Message);
        _settings.Set("some_setting", "1");
        Assert.Contains(FakeGateway.Token, _secrets.Load(AxiomCloudAccount.SessionSecretName));
        Assert.DoesNotContain(FakeGateway.Token, System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(_folder, "axiom_data.db"))));
        Assert.Throws<ArgumentException>(() => _settings.Set(AxiomCloudAccount.SessionSecretName, "x"));

        AxiomCloudAccount next = NewAccount();
        await next.RestoreAsync();
        Assert.Equal(Mail, next.Email);
        Assert.False(next.InUse); // No plan, so chats stay where they are.
        Assert.False(_chat.HasValidManagedEndpoint);
    }

    [Fact]
    public async Task ASessionOfAnotherGatewayOrOneThatExpiredIsNotUsed()
    {
        void Store(string endpoint, DateTimeOffset expires) => _secrets.Save(AxiomCloudAccount.SessionSecretName,
            JsonSerializer.Serialize(new StoredAxiomAccount(endpoint, new AxiomDesktopSession(FakeGateway.Token, Mail, expires))));
        string own = AxiomAccountClient.ParseEndpoint(_gateway.Url)!.AbsoluteUri;
        foreach ((string endpoint, int days) in new[] { ("https://elsewhere.example/v1/", 5), (own, -1) })
        {
            Store(endpoint, DateTimeOffset.UtcNow.AddDays(days));
            AxiomCloudAccount account = NewAccount();
            await account.RestoreAsync();
            Assert.False(account.SignedIn);
        }
        _secrets.Save(AxiomCloudAccount.SessionSecretName, "{broken");
        AxiomCloudAccount broken = NewAccount();
        await broken.RestoreAsync();
        Assert.False(broken.SignedIn);
    }

    [Fact]
    public async Task AWrongCodeAndAnUnreachableGatewaySaySo()
    {
        AxiomCloudAccount account = NewAccount();
        await account.ConfirmAsync(Mail, "000000", string.Empty);
        Assert.Contains("invalid or expired", account.Message);
        _gateway.Dispose();
        await account.ConfirmAsync(Mail, FakeGateway.Code, string.Empty);
        Assert.Contains("couldn’t complete the account request", account.Message);
        Assert.False(account.IsWorking);
    }

    [Fact]
    public async Task RecoveryNeedsTheSavedKey()
    {
        AxiomCloudAccount account = NewAccount();
        account.ToggleRecovery();
        Assert.True(account.IsRecovering);
        await account.ConfirmAsync(Mail, FakeGateway.Code, "axr_wrong");
        Assert.Contains("Recovery failed", account.Message);
        await account.ConfirmAsync(Mail, FakeGateway.Code, FakeGateway.RecoveryKey);
        Assert.Contains("Account recovered as " + Mail, account.Message);
        Assert.False(account.IsRecovering);
    }

    [Fact]
    public async Task ARecoveryKeyThatCouldNotBeCopiedIsKeptForTheNextTry()
    {
        AxiomCloudAccount account = await SignInAsync();
        _copyWorks = false;
        await account.CopyRecoveryKeyAsync();
        Assert.Equal("Retry copying key", account.RecoveryKeyText);
        Assert.True(account.ShowsRecoveryKey);
        _copyWorks = true;
        await account.CopyRecoveryKeyAsync();
        Assert.Equal(FakeGateway.RecoveryKey, Assert.Single(_copied));
        Assert.Equal(1, _gateway.Requests.Count(request => request.EndsWith("recovery-key"))); // Not a second key.
        Assert.False(account.HasUncopiedRecoveryKey);
    }

    [Fact]
    public async Task TheTrialSendsOnlyAHashOfTheComputerAndSwitchesChatsOver()
    {
        _gateway.Trial = "offered";
        AxiomCloudAccount account = await SignInAsync();
        Assert.True(account.ShowsTrial);
        Assert.Equal("Start free trial ($0.50)", account.TrialText);
        Assert.Contains("no card needed", account.SubscriptionText);
        await account.StartTrialAsync();

        JsonNode body = _gateway.Bodies.Last(body => body["deviceKey"] != null);
        Assert.Equal(AxiomTrialDevice.ComputeKey("0123456789abcdef0123456789abcdef"), body["deviceKey"]!.GetValue<string>());
        Assert.DoesNotContain(_gateway.Bodies, sent => sent.ToJsonString().Contains("0123456789abcdef", StringComparison.OrdinalIgnoreCase));
        Assert.True(account.InUse);
        Assert.Equal(OpenRouterChatService.AxiomManagedModelId, _model);
        Assert.True(_chat.HasValidManagedEndpoint);
        Assert.True(account.HasAllowance);
        Assert.False(account.HasPaidPlan);
        Assert.StartsWith("Free trial · $0.50 of $0.50 left · Ends ", account.SubscriptionText);
    }

    [Theory]
    [InlineData("trial_device_used", "already used on this computer")]
    [InlineData("trial_daily_limit", "Try again tomorrow")]
    [InlineData("something_else", "couldn’t start the free trial")]
    public async Task ARefusedTrialSaysWhy(string code, string text)
    {
        _gateway.Trial = "offered";
        AxiomCloudAccount account = await SignInAsync();
        _gateway.TrialError = code;
        await account.StartTrialAsync();
        Assert.Contains(text, account.SubscriptionText);
        Assert.False(account.InUse);
        Assert.False(_chat.HasValidManagedEndpoint);
    }

    [Fact]
    public async Task APlanIsUsedAtOnceUnlessTheUserHasAnOwnKeyOrSwitchedItOff()
    {
        _gateway.Paid = true;
        AxiomCloudAccount account = await SignInAsync();
        Assert.True(account.InUse);
        Assert.True(account.HasPaidPlan);
        Assert.StartsWith("$4.00 of inference available · Period ends ", account.SubscriptionText);

        account.ToggleUse();
        Assert.False(account.InUse);
        Assert.Equal(OpenRouterChatService.DefaultModelId, _model);
        await account.RefreshAsync();
        Assert.False(account.InUse); // Switched off stays off.

        _settings.Set(AxiomCloudAccount.UseSetting, string.Empty);
        _chat.SetApiKey("sk-or-v1-" + new string('0', 64));
        await account.RefreshAsync();
        Assert.False(account.InUse);
    }

    [Fact]
    public async Task ARunInProgressKeepsItsAccount()
    {
        _gateway.Paid = true;
        AxiomCloudAccount account = await SignInAsync();
        _busy = true;
        account.ToggleUse();
        await account.SignOutAsync();
        Assert.True(account.SignedIn);
        Assert.True(account.InUse);
        Assert.Contains("Wait for the current reply", account.Message);
    }

    [Fact]
    public async Task SigningOutForgetsTheSessionHereAndThere()
    {
        _gateway.Paid = true;
        AxiomCloudAccount account = await SignInAsync();
        await account.SignOutAsync();
        await account.Saved;
        Assert.False(account.SignedIn);
        Assert.Null(account.Status);
        Assert.Null(_secrets.Load(AxiomCloudAccount.SessionSecretName));
        Assert.False(_chat.HasValidManagedEndpoint);
        Assert.Equal(OpenRouterChatService.DefaultModelId, _model);
        Assert.Contains(_gateway.Requests, request => request.EndsWith("accounts/sign-out"));
        Assert.Equal("Not active", account.Usage.SessionPercent);
    }

    [Fact]
    public async Task ASessionTheGatewayNoLongerKnowsIsForgotten()
    {
        _gateway.Paid = true;
        AxiomCloudAccount account = await SignInAsync();
        _gateway.SessionEnded = true;
        await account.RefreshAsync();
        await account.Saved;
        Assert.False(account.SignedIn);
        Assert.False(account.InUse);
        Assert.Null(_secrets.Load(AxiomCloudAccount.SessionSecretName));
        Assert.Contains("expired or was signed out elsewhere", account.Message);
    }

    [Fact]
    public async Task CheckoutOpensOnlyStripeAndThePlanIsFoundOnReturn()
    {
        AxiomCloudAccount account = await SignInAsync();
        _gateway.CheckoutUrl = "https://checkout.stripe.com.evil.example/pay";
        await account.OpenBillingAsync(portal: false);
        Assert.Empty(_opened);
        Assert.Contains("Stripe couldn’t open", account.SubscriptionText);

        _gateway.CheckoutUrl = "https://checkout.stripe.com/c/pay/test";
        await account.OpenBillingAsync(portal: false);
        Assert.Equal(_gateway.CheckoutUrl, Assert.Single(_opened));
        Assert.True(account.ShowsRefresh);
        Assert.Contains("activate your plan automatically", account.SubscriptionText);

        _gateway.Paid = true;
        await account.RefreshBillingAsync();
        Assert.True(account.HasPaidPlan);
        Assert.False(account.ShowsRefresh);
        int before = _gateway.Requests.Count;
        await account.SyncOnReturnAsync(); // Nothing is awaited any more.
        Assert.Equal(before, _gateway.Requests.Count);
    }

    [Fact]
    public async Task UsageShowsWhatIsKnownAndNeverAFreshAllowanceWhenItIsNot()
    {
        _gateway.Paid = true;
        AxiomCloudAccount account = await SignInAsync();
        AxiomUsageView usage = account.Usage;
        Assert.Null(usage.Notice);
        Assert.Equal(("42% used", 42), (usage.SessionPercent, usage.SessionFill));
        Assert.Equal("Resets in 1 hr 30 min", usage.SessionReset);
        Assert.Equal(("<1% used", 0.4), (usage.WeekPercent, usage.WeekFill));
        Assert.Contains("$4.00 remaining this period · Renews ", usage.Footer);

        _gateway.Broken = true;
        await account.RefreshAsync();
        Assert.Equal("Unknown", account.Usage.SessionPercent);
        Assert.Contains("Could not load", account.Usage.Notice);
        Assert.True(account.SignedIn);
    }

    [Theory]
    [InlineData(0, "Starts with your first message")]
    [InlineData(0.2, "Resets in 1 min")]
    [InlineData(60, "Resets in 1 hr")]
    [InlineData(125, "Resets in 2 hr 5 min")]
    public void TheResetIsNamedInHoursAndMinutes(double minutes, string text) => Assert.Equal(text, AxiomCloudAccount.ResetText(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void ThisComputerHasAnId()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Linux and macOS only.");
        string? id = HardwareProbes.MachineId();
        if (id == null && OperatingSystem.IsLinux())
            Assert.Skip("This system has no machine ID file.");
        Assert.True(id!.Length >= 32);
        Assert.Equal(id, HardwareProbes.MachineId());
    }

    private sealed class FakeGateway : IDisposable
    {
        public const string Code = "123456";
        public static readonly string Token = new('a', 64), RecoveryKey = "axr_" + new string('b', 64);
        private readonly HttpListener _listener = new();

        public FakeGateway()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    try { await AnswerAsync(await _listener.GetContextAsync()); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                }
            });
        }

        public string Url { get; }
        public List<string> Requests { get; } = [];
        public List<JsonNode> Bodies { get; } = [];
        public int CodeStatus { get; set; } = 202;
        public string Trial { get; set; } = "none";
        public string? TrialError { get; set; }
        public bool Paid { get; set; }
        public bool SessionEnded { get; set; }
        public bool Broken { get; set; }
        public string CheckoutUrl { get; set; } = "https://checkout.stripe.com/c/pay/test";

        private async Task AnswerAsync(HttpListenerContext context)
        {
            string path = context.Request.Url!.AbsolutePath["/v1/".Length..];
            Requests.Add(path);
            JsonNode? body = context.Request.HasEntityBody ? await JsonNode.ParseAsync(context.Request.InputStream) : null;
            if (body != null)
                Bodies.Add(body);
            bool known = context.Request.Headers["Authorization"] == "Bearer " + Token && !SessionEnded;
            string? Field(string name) => body?[name]?.GetValue<string>();
            object session = new { token = Token, email = Field("email"), expiresAt = DateTimeOffset.UtcNow.AddDays(30) };
            (int status, object answer) = path switch
            {
                "accounts/request-code" => (CodeStatus, new { }),
                "accounts/sign-in" => Field("code") == Code ? (200, session) : (401, new { }),
                "accounts/recover" => Field("code") == Code && Field("recoveryKey") == RecoveryKey ? (200, session) : (401, new { }),
                _ when !known => (401, new { }),
                _ when Broken => (500, new { }),
                "accounts/recovery-key" => (200, new { recoveryKey = RecoveryKey }),
                "accounts/sign-out" => (204, new { }),
                "subscription" => (200, State()),
                "subscription/sync" => (200, new { }),
                "subscription/checkout" => (200, new { url = CheckoutUrl }),
                "subscription/trial" when TrialError != null => (409, new { error = new { code = TrialError, message = "No." } }),
                "subscription/trial" => (200, Start()),
                _ => (404, new { })
            };
            context.Response.StatusCode = status;
            if (status != 204)
                await context.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(answer));
            context.Response.Close();
        }

        private object Start()
        {
            Trial = "active";
            return new { };
        }

        private object State()
        {
            DateTimeOffset end = DateTimeOffset.UtcNow.AddDays(20);
            bool active = Trial == "active";
            long allowance = Paid ? 5_250_000 : active ? 500_000 : 0;
            return new
            {
                service = "axiom-managed-inference", sandbox = false, monthlyUsd = 9,
                balance = new { allowanceMicros = allowance, spentMicros = 0, reservedMicros = 0, availableMicros = Paid ? 4_000_000 : allowance },
                billingStatus = Paid ? "active" : active ? "trial" : "none",
                renewsAt = Paid || active ? end : (DateTimeOffset?)null,
                usage = new
                {
                    session = new { usedMicros = 42, limitMicros = 100, usedPercent = 42.0, active = true, resetsAt = DateTimeOffset.UtcNow.AddMinutes(89.5), windowHours = 3 },
                    week = new { usedMicros = 4, limitMicros = 1000, usedPercent = 0.4, active = true, resetsAt = end }
                },
                trial = new { offered = Trial == "offered", eligible = Trial == "offered", claimed = active, active, allowanceMicros = 500_000, endsAt = active ? end : (DateTimeOffset?)null }
            };
        }

        public void Dispose() => _listener.Close();
    }
}
