using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Axiom.Core.Chat;
using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.Mcp;
using Xunit;
using static Axiom.Core.Tests.FakeChatServer;

namespace Axiom.Core.Tests;

/// <summary>The connectors against a made-up Google, GitHub and Todoist on this computer. Nothing leaves it.</summary>
[Collection("computer use")] // One of them runs it, and only one can run at a time.
public sealed class ConnectorTests : IDisposable
{
    private static readonly string AccessToken = "made-up-access-" + new string('a', 3000);
    private readonly FakeServices _fake = new();
    private readonly KeyStore _secrets = new();
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _opened = [];

    public ConnectorTests()
    {
        McpHttp.TestServer = _fake.Url;
        McpHttp.OpenBrowser = url => _ = Task.Run(async () =>
        {
            _opened.Add(url);
            // The browser: follow the sign-in page's redirect back to the app.
            using var browser = new HttpClient(McpHttp.CreateHandler());
            await browser.GetAsync(url);
        });
        foreach (string name in new[] { "AXIOM_GOOGLE_OAUTH_CLIENT_ID", "AXIOM_GOOGLE_OAUTH_CLIENT_SECRET",
                     "AXIOM_GITHUB_OAUTH_CLIENT_ID", "AXIOM_TODOIST_CLIENT_ID", "AXIOM_TODOIST_CLIENT_SECRET" })
            Environment.SetEnvironmentVariable(name, "made-up-" + name.Length);
    }

    public void Dispose()
    {
        McpHttp.TestServer = null;
        _fake.Dispose();
    }

    private McpConnectorService NewService(out McpSecureStore store) => new(store = new McpSecureStore(_secrets));

    [Fact]
    public async Task GoogleSignInSavesTheTokensInPartsAndSigningOutRemovesThem()
    {
        McpConnectorService service = NewService(out McpSecureStore store);

        Assert.Equal("someone@example.com", await service.ConnectGoogleAccountAsync(default));
        Assert.True(await store.Pending);
        Assert.StartsWith("http://127.0.0.1:", _fake.RedirectUri);
        Assert.Contains("code_challenge_method=S256", _fake.AuthorizeQuery);

        // Parts short enough for the Mac keychain.
        List<string> parts = NamesWith("mcp_state_").Where(name => !name.EndsWith(".count")).ToList();
        Assert.True(parts.Count > 1);
        Assert.All(parts, name => Assert.InRange(_secrets.Load(name)!.Length, 1, 2000));
        // Nothing on disk holds a token.
        Assert.DoesNotContain(Directory.EnumerateFiles(AppDataPaths.Root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }),
            file => ReadShared(file).Contains("made-up-access-", StringComparison.Ordinal));

        McpConnectorService again = NewService(out McpSecureStore secondStore);
        Assert.Equal(2, again.GetConnectedConnectors().Count);
        again.DisconnectAllGoogle();
        Assert.True(await secondStore.Pending);
        Assert.Empty(NewService(out _).GetConnectedConnectors());
        Assert.Empty(NamesWith("mcp_state_"));
    }

    [Fact]
    public async Task ComputerUseLearnsWhoOwnsTheUsersRepositoryFromTheConnectedGitHub()
    {
        McpConnectorService service = NewService(out McpSecureStore store);
        await service.ConnectGitHubAsync(default, new ListProgress());
        Assert.True(await store.Pending);
        List<string> asked = [];
        var agent = new Axiom.Core.ComputerUse.ComputerUseAgent(new FakeDesktop(), new FakeViews(), new FakeEncoder())
        {
            ModelHealth = _ => Task.FromResult(new OpenRouterModelHealth(true, 99, 99, 99, false, "TestProvider")),
            Complete = (_, payload, _, _) => { asked.Add(payload); return Task.FromResult((payload.StartsWith("[COMPUTER USE GOAL]", StringComparison.Ordinal) ? DesktopSessionTests.Run.Done : "no plan", "")); },
        };
        using var server = new FakeChatServer();
        var cloud = new OpenRouterChatService();
        cloud.SetCustomEndpoint(server.Url, "test-key-not-real-123", "test-vision", contextWindowTokens: 32768);
        var workplace = new Axiom.Core.Workplace.AgentWorkspace(cloud, new Axiom.Core.Local.LocalChatEngine(),
            new AxiomCapabilityRegistry(Path.Combine(TestSetup.NewFolder(), "skills.json"))) { ComputerUse = agent, Connectors = () => service };
        workplace.StartNew(TestSetup.NewFolder());
        workplace.UseModel(Axiom.Core.Workplace.WorkplaceBackend.Hybrid);

        Assert.True(await workplace.SendAsync("@ComputerUse open my GitHub repository called garden"));

        Assert.Contains(asked, payload => payload.Contains("https://github.com/made-up-user/garden", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASignInWithTheWrongStateIsRefused()
    {
        _fake.State = "not-the-one";
        McpConnectorService service = NewService(out _);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectGoogleAccountAsync(default));

        Assert.Contains("state mismatch", error.Message);
        Assert.Empty(service.GetConnectedConnectors());
    }

    [Fact]
    public async Task GitHubShowsItsDeviceCodeAndTodoistSignsInOnItsFixedPort()
    {
        McpConnectorService service = NewService(out McpSecureStore store);
        var progress = new ListProgress();

        Assert.Equal("made-up-user", await service.ConnectGitHubAsync(default, progress));
        Assert.Contains(progress.Messages, message => message.StartsWith("DEVICE_CODE|WDJB-MJHT|"));
        await service.ConnectTodoistAsync(default);
        Assert.Equal(TodoistOAuthService.RedirectUri, _fake.RedirectUri);
        Assert.True(await store.Pending);
        Assert.Equal(2, NewService(out _).GetConnectedConnectors().Count);
    }

    /// <summary>What the three services are asked: the right page, the app's own name, the same rights as on Windows and the way back.</summary>
    [Fact]
    public async Task EachSignInAsksTheRightPageWithTheAppsNameAndItsRights()
    {
        McpConnectorService service = NewService(out McpSecureStore store);
        static Dictionary<string, string> Fields(string query) => query.TrimStart('?').Split('&').Select(part => part.Split('=', 2))
            .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1].Replace('+', ' ')));
        static string Name(string variable) => "made-up-" + variable.Length;

        await service.ConnectGoogleAccountAsync(default);
        var google = new Uri(Assert.Single(_opened));
        Assert.Equal("https://accounts.google.com/o/oauth2/v2/auth", google.GetLeftPart(UriPartial.Path));
        Dictionary<string, string> asked = Fields(google.Query), traded = Fields(_fake.Bodies["/oauth2.googleapis.com/token"]);
        Assert.Equal(Name("AXIOM_GOOGLE_OAUTH_CLIENT_ID"), asked["client_id"]);
        Assert.Equal("openid email https://www.googleapis.com/auth/gmail.modify https://www.googleapis.com/auth/drive", asked["scope"]);
        Assert.Matches(@"^http://127\.0\.0\.1:\d+/oauth2/callback/$", asked["redirect_uri"]);
        Assert.Equal((asked["client_id"], asked["redirect_uri"], Name("AXIOM_GOOGLE_OAUTH_CLIENT_SECRET"), "made-up-code"),
            (traded["client_id"], traded["redirect_uri"], traded["client_secret"], traded["code"]));
        // The secret goes to Google's token address only, never through the browser.
        Assert.DoesNotContain(Name("AXIOM_GOOGLE_OAUTH_CLIENT_SECRET") + "&", google.Query + "&");
        _opened.Clear();

        await service.ConnectTodoistAsync(default);
        var todoist = new Uri(Assert.Single(_opened));
        Assert.Equal("https://app.todoist.com/oauth/authorize", todoist.GetLeftPart(UriPartial.Path));
        (asked, traded) = (Fields(todoist.Query), Fields(_fake.Bodies["/api.todoist.com/oauth/access_token"]));
        Assert.Equal((Name("AXIOM_TODOIST_CLIENT_ID"), "data:read_write,data:delete,project:delete", "http://127.0.0.1:17466/oauth2/callback/"),
            (asked["client_id"], asked["scope"], asked["redirect_uri"]));
        Assert.Equal((asked["client_id"], Name("AXIOM_TODOIST_CLIENT_SECRET"), "made-up-code"), (traded["client_id"], traded["client_secret"], traded["code"]));
        _opened.Clear();

        await service.ConnectGitHubAsync(default, new ListProgress());
        asked = Fields(_fake.Bodies["/github.com/login/device/code"]);
        Assert.Equal((Name("AXIOM_GITHUB_OAUTH_CLIENT_ID"), "repo read:user user:email read:org gist workflow project"), (asked["client_id"], asked["scope"]));
        Assert.All(_opened, page => Assert.StartsWith("https://github.com/login/device", page));
        Assert.True(await store.Pending);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteHappensOnlyAfterAYes(bool? answer)
    {
        McpConnectorService service = NewService(out _);
        await service.ConnectGoogleAccountAsync(default);
        using var model = new FakeChatServer(Call("gmail_send", """{"to":"a@example.com","subject":"Hi","body":"Hello"}"""), new Reply(["Done"]));
        var cloud = new OpenRouterChatService();
        cloud.SetCustomEndpoint(model.Url, "test-key-not-real-123", "test-model", contextWindowTokens: 128_000);
        var engine = new CloudChatEngine(cloud) { ModelId = OpenRouterChatService.CustomEndpointModelId, Connectors = service };
        string? asked = null;
        if (answer is { } yes)
            engine.ConfirmWrite = question =>
            {
                asked = question;
                return Task.FromResult(yes);
            };

        await engine.SendAsync(new ObservableCollection<ChatMessage> { new("user", "Send a mail to a@example.com with @Gmail") }, [], default);

        Assert.Equal(answer == true ? 1 : 0, _fake.Sent);
        string second = model.Requests[1].GetRawText();
        if (answer == true)
            Assert.Contains("made-up-message-id", second);
        else
            Assert.Contains(JsonSerializer.Serialize(NormalChatToolHarness.DeclinedToolResult)[1..20], second);
        if (answer != null)
            Assert.StartsWith("The model wants to use Gmail to make a change:", asked);
        // The connector instruction travels with the turn and names the mention.
        Assert.Contains("@Gmail (Gmail)", model.Requests[0].GetRawText());
    }

    private List<string> NamesWith(string prefix)
    {
        string profile = prefix + (AppDataPaths.ProfileLabel == "custom"
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(AppDataPaths.Root)))[..12]
            : AppDataPaths.ProfileLabel);
        return Enumerable.Range(0, 20).Select(part => $"{profile}.{part}").Append(profile + ".count")
            .Where(name => _secrets.Load(name) != null).ToList();
    }

    private static string ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new StreamReader(stream).ReadToEnd();
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private sealed class KeyStore : ISecretStore
    {
        private readonly Dictionary<string, string> _values = [];
        public bool Locked { get; set; }
        public bool IsPersistent => true;
        public string Status => "test store";
        public bool Save(string name, string value)
        {
            if (Locked)
                return false;
            if (value.Length == 0)
                _values.Remove(name);
            else
                _values[name] = value;
            return true;
        }
        public string? Load(string name) => _values.GetValueOrDefault(name);
    }

    [Fact]
    public async Task ALockedKeyStoreIsReported()
    {
        _secrets.Locked = true;
        McpConnectorService service = NewService(out McpSecureStore store);

        await service.ConnectGoogleAccountAsync(default);

        Assert.False(await store.Pending);
        Assert.Empty(NamesWith("mcp_state_"));
    }

    private sealed class ListProgress : IProgress<string>
    {
        public List<string> Messages { get; } = [];
        public void Report(string value) => Messages.Add(value);
    }

    private sealed class FakeServices : IDisposable
    {
        private readonly HttpListener _listener;

        public FakeServices()
        {
            (_listener, string address) = FakeChatServer.Listen();
            Url = new Uri(address);
            _ = Task.Run(ServeAsync);
        }

        public Uri Url { get; }
        public string? State { get; set; }
        public string RedirectUri { get; private set; } = string.Empty;
        public string AuthorizeQuery { get; private set; } = string.Empty;
        public int Sent { get; private set; }
        public System.Collections.Concurrent.ConcurrentDictionary<string, string> Bodies { get; } = [];

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                Answer(context);
            }
        }

        private void Answer(HttpListenerContext context)
        {
            string path = context.Request.Url!.AbsolutePath;
            if (path.EndsWith("/authorize") || path.EndsWith("/auth"))
            {
                AuthorizeQuery = context.Request.Url.Query;
                RedirectUri = context.Request.QueryString["redirect_uri"] ?? TodoistOAuthService.RedirectUri;
                context.Response.Redirect($"{RedirectUri}?code=made-up-code&state={State ?? context.Request.QueryString["state"]}");
                context.Response.Close();
                return;
            }
            using (var sent = new StreamReader(context.Request.InputStream))
                Bodies[path] = sent.ReadToEnd();
            object body = path switch
            {
                "/oauth2.googleapis.com/token" => new { access_token = AccessToken, refresh_token = "made-up-refresh", expires_in = 3600 },
                "/www.googleapis.com/oauth2/v2/userinfo" => new { email = "someone@example.com" },
                "/github.com/login/device/code" => new { device_code = "made-up-device", user_code = "WDJB-MJHT", verification_uri = "https://github.com/login/device", interval = 5, expires_in = 60 },
                "/github.com/login/oauth/access_token" => new { access_token = "made-up-github-token" },
                "/api.github.com/user" => new { login = "made-up-user" },
                "/api.github.com/user/repos" => new[] { new { full_name = "made-up-user/garden", @private = false, default_branch = "main", html_url = "https://github.com/made-up-user/garden" } },
                "/api.todoist.com/oauth/access_token" => new { access_token = "made-up-todoist-token" },
                _ when path.EndsWith("/messages/send") => Count(),
                _ => new { }
            };
            context.Response.ContentType = "application/json";
            context.Response.Close(JsonSerializer.SerializeToUtf8Bytes(body), willBlock: true);
        }

        private object Count()
        {
            Sent++;
            return new { id = "made-up-message-id", threadId = "made-up-thread" };
        }

        public void Dispose() => _listener.Close();
    }
}
