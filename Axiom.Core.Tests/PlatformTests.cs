using System.Diagnostics;
using Axiom.Core.Platform;
using Malx_AI;
using Malx_AI.Agent;
using Xunit;

namespace Axiom.Core.Tests;

[Collection(SandboxTests.Switch)]
public sealed class PlatformTests
{
    private const string Key = "test-key-not-real-123";

    [Fact]
    public async Task EndingAProgramEndsWhatItStarted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows keeps .NET's own way.");
        CancellationToken token = TestContext.Current.CancellationToken;
        static List<int> Below(int parent) => [.. ProcessTree.Children(parent).SelectMany(child => new[] { child }.Concat(Below(child)))];
        static bool Runs(int id)
        {
            try
            {
                using Process found = Process.GetProcessById(id);
                return !found.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
        // One child has children of its own and ignores being asked to stop.
        using Process process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "sleep 61 & (trap '' TERM HUP; sleep 62 & sleep 63; true) & wait"]))!;
        List<int> all = [];
        for (int i = 0; i < 100 && all.Count < 4; i++, await Task.Delay(50, token))
            all = Below(process.Id);
        Assert.Equal(4, all.Count);
        Assert.Contains(process.Id, ProcessTree.Children(Environment.ProcessId));

        ProcessTree.Kill(process);

        Assert.True(process.WaitForExit(3000));
        for (int i = 0; i < 60 && all.Any(Runs); i++)
            await Task.Delay(50, token);
        Assert.DoesNotContain(all, id => Runs(id));
        ProcessTree.Kill(process); // it has ended: nothing happens
    }

    [Fact]
    public void ARefusedKeyStoreKeepsTheKeyInMemoryOnly()
    {
        string folder = TestSetup.NewFolder();
        ISecretStore store = new BrokenStore();
        var settings = new SettingsStore(Path.Combine(folder, "axiom_data.db"), store);

        Assert.False(store.Save(SettingsStore.OpenRouterKeyName, Key));
        settings.Set("other", "value");

        Assert.Equal(Key, store.Load(SettingsStore.OpenRouterKeyName));
        Assert.False(store.IsPersistent);
        Assert.Contains("memory", store.Status);
        Assert.DoesNotContain(Directory.GetFiles(folder), file => File.ReadAllText(file).Contains(Key));
        Assert.Null(new BrokenStore().Load(SettingsStore.OpenRouterKeyName));
    }

    [Fact]
    public void TheMacKeychainKeepsReplacesAndForgets()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Needs a Mac.");
        ISecretStore store = new MacKeychainSecretStore();
        const string name = "axiom_unit_test";
        try
        {
            foreach (string value in new[] { "first", "with \"quotes\", spaces and é漢", new string('x', 2000) })
            {
                Assert.True(store.Save(name, value), store.Status);
                Assert.Equal(value, new MacKeychainSecretStore().Load(name));
            }
            Assert.False(store.Save(name, new string('x', 5000))); // Too long: in memory only, never cut.
            Assert.Equal(5000, store.Load(name)!.Length);
        }
        finally
        {
            Assert.True(store.Save(name, ""));
        }
        Assert.Null(new MacKeychainSecretStore().Load(name));
        Assert.Throws<ArgumentException>(() => store.Load("a -w b"));
    }

    [Theory]
    [InlineData(SettingsStore.OpenRouterKeyName)]
    [InlineData(SettingsStore.CustomEndpointKeyName)]
    public void TheSettingsFileRefusesKeys(string name) =>
        Assert.Throws<ArgumentException>(() => new SettingsStore(Path.Combine(TestSetup.NewFolder(), "s.db"), new MemorySecretStore("")).Set(name, Key));

    [Fact]
    public void SettingsSurviveANewStore()
    {
        string file = Path.Combine(TestSetup.NewFolder(), "axiom_data.db");
        new SettingsStore(file, new MemorySecretStore("")).Set("app_theme_id", "nord");
        Assert.Equal("nord", new SettingsStore(file, new MemorySecretStore("")).Get("app_theme_id"));
        Assert.Equal("", new SettingsStore(file, new MemorySecretStore("")).Get("missing"));
    }

    [Theory]
    [InlineData("https://example.com/a?b=c", true)]
    [InlineData("mailto:a@example.com", true)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("vscode://open", false)]
    [InlineData("/usr/bin/env", false)]
    [InlineData("--help", false)]
    public void OnlyWebAndMailLinksOpen(string url, bool allowed) => Assert.Equal(allowed, CommandLinkOpener.IsAllowed(url));

    [Fact]
    public async Task NoWayOfWritingAPathLeadsIntoASystemFolder()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "On Windows the protected folders are found by name anywhere in the path.");
        string folder = TestSetup.NewFolder();
        Directory.CreateSymbolicLink(Path.Combine(folder, "link"), "/etc");
        string up = string.Concat(Enumerable.Repeat("../", 40));
        var executor = new AgentToolExecutor(AgentScope.WholeComputer());
        foreach (string path in new[] { "/etc/axiom-test", folder + "/" + up + "etc/axiom-test", up + "etc/axiom-test", folder + "/link/axiom-test" })
            foreach (string tool in new[] { AgentToolNames.WriteFile, AgentToolNames.AppendFile, AgentToolNames.EditFile })
            {
                AgentToolResult result = await executor.ExecuteAsync(new AgentToolCall(tool, new Dictionary<string, string> { ["path"] = path, ["content"] = "x", ["old_string"] = "a", ["new_string"] = "b" }), default);
                Assert.False(result.Succeeded);
                Assert.Contains("protected system folders", result.Error ?? result.Output);
            }
        Assert.False(File.Exists("/etc/axiom-test"));

        AgentToolResult allowed = await executor.ExecuteAsync(new AgentToolCall(AgentToolNames.WriteFile, new Dictionary<string, string> { ["path"] = Path.Combine(folder, "notes.txt"), ["content"] = "x" }), default);
        Assert.True(allowed.Succeeded, allowed.Error);
        Assert.True(File.Exists(Path.Combine(folder, "notes.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentCommandsAreRefusedOffWindows(bool entireComputer)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Commands run on Windows, where the project-folder check works.");
        string folder = TestSetup.NewFolder(), marker = Path.Combine(folder, "ran.txt");
        var executor = new AgentToolExecutor(entireComputer ? AgentScope.WholeComputer() : AgentScope.Folder(folder));
        foreach (string tool in new[] { AgentToolNames.RunCommand, AgentToolNames.StartBackgroundTask })
        {
            AgentToolResult result = await executor.ExecuteAsync(new AgentToolCall(tool, new Dictionary<string, string> { ["command"] = $"touch {marker}" }), default);
            Assert.False(result.Succeeded);
            Assert.Contains("Commands are turned off", result.Error ?? result.Output);
        }
        Assert.False(File.Exists(marker));
        Assert.False(PlatformServices.CreateForThisSystem().AgentShell.IsEnabled);
    }

    private sealed class BrokenStore : SystemSecretStore
    {
        protected override string StoreName => "nothing";
        protected override void SaveCore(string name, string value) => throw new SecretStoreException("No keyring.");
        protected override void DeleteCore(string name) => throw new SecretStoreException("No keyring.");
        protected override string? LoadCore(string name) => throw new SecretStoreException("No keyring.");
    }
}
