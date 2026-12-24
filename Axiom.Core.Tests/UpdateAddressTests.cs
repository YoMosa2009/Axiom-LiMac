using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Axiom.Core.Updates;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>The project's page can be renamed: GitHub then answers with a redirect, which every installed copy must follow.</summary>
public sealed class UpdateAddressTests
{
    [Fact]
    public async Task ARenamedPageStillGivesTheListAndTheFile()
    {
        byte[] package = RandomNumberGenerator.GetBytes(5000);
        const string name = "Axiom-v99.0.0-linux-x64.tar.gz";
        var (listener, address) = FakeChatServer.Listen();
        using var _ = listener;
        string answer = JsonSerializer.Serialize(new
        {
            tag_name = "v99.0.0", prerelease = false, draft = false, body = "", html_url = address,
            assets = new[] { new { name, browser_download_url = address + "old/" + name, size = package.Length, digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(package)) } },
        });
        var asked = new List<string>();
        Task serve = Task.Run(async () =>
        {
            for (int i = 0; i < 4; i++)
            {
                HttpListenerContext context = await listener.GetContextAsync();
                string path = context.Request.Url!.AbsolutePath;
                asked.Add(path);
                if (path.StartsWith("/old/"))
                {
                    context.Response.StatusCode = path.EndsWith(name) ? 302 : 301;
                    context.Response.RedirectLocation = address + "new/" + path["/old/".Length..];
                }
                else
                    context.Response.OutputStream.Write(path.EndsWith(name) ? package : Encoding.UTF8.GetBytes(answer));
                context.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        UpdateSource before = UpdateCheckService.Source;
        string? file = null;
        try
        {
            UpdateCheckService.Source = new(address + "old/latest", (json, installed) => PortRelease.Parse(json, installed, "linux-x64", false), new Version(1, 18, 0, 9));
            UpdateCheckResult? update = await UpdateCheckService.CheckForUpdateAsync(TestContext.Current.CancellationToken);
            Assert.True(update is { IsNewerVersionAvailable: true, HasPackageAsset: true });
            file = await UpdateCheckService.DownloadPackageAsync(update, null, TestContext.Current.CancellationToken);
            Assert.Equal(package, await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
            await serve;
            Assert.Equal(["/old/latest", "/new/latest", "/old/" + name, "/new/" + name], asked);
        }
        finally
        {
            UpdateCheckService.Source = before;
            if (file != null)
                File.Delete(file);
        }
    }

    /// <summary>A test copy moves over to the final version by itself, and never back, to an old one or to one without a package for it.</summary>
    [Theory]
    [InlineData("1.18.0.12", "1.19.0", true, "1.19.0")]
    [InlineData(null, "1.19.0", true, "1.19.0")]
    [InlineData("1.18.0.12", "1.18.0", true, "1.18.0.12")]
    [InlineData("1.18.0.12", "1.19.0", false, "1.18.0.12")]
    [InlineData("1.20.0.1", "1.19.0", true, "1.20.0.1")]
    [InlineData("1.18.0.12", null, true, "1.18.0.12")]
    [InlineData(null, "1.18.0", true, null)]
    public async Task ATestCopyMovesOverToTheFinalVersion(string? test, string? final, bool forThisSystem, string? offered)
    {
        static object Release(string version, bool prerelease, string runtime) => new
        {
            tag_name = "v" + version, prerelease, draft = false, body = "", html_url = "https://example.com",
            assets = new[] { new { name = $"Axiom-v{version}-{runtime}.tar.gz", browser_download_url = "https://example.com/a", size = 5, digest = "sha256:" + new string('a', 64) } },
        };
        var (listener, address) = FakeChatServer.Listen();
        using var _ = listener;
        Task serve = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                HttpListenerContext context = await listener.GetContextAsync();
                bool tests = context.Request.Url!.AbsolutePath == "/tests";
                string? version = tests ? test : final;
                if (version == null)
                    context.Response.StatusCode = 503;
                else
                    context.Response.OutputStream.Write(JsonSerializer.SerializeToUtf8Bytes(tests
                        ? new[] { Release(version, true, "linux-x64") } : Release(version, false, forThisSystem ? "linux-x64" : "win-x64")));
                context.Response.Close();
            }
        }, TestContext.Current.CancellationToken);
        UpdateSource before = UpdateCheckService.Source;
        try
        {
            var updates = new UpdateController(PortInstall.Find(TestSetup.NewFolder(), "linux-x64", new Version(1, 18, 0, 11)), address + "tests", true, () => Task.CompletedTask, address + "final");
            await updates.CheckAsync();
            await serve;
            if (offered == null)
                Assert.False(updates.IsBannerOpen);
            else
                Assert.Equal($"Axiom v{offered} is available", updates.Title);
        }
        finally { UpdateCheckService.Source = before; }
    }

    /// <summary>By hand only: the real page under its old name, as an installed Windows copy asks for it. Reads, installs nothing.</summary>
    [Fact]
    public async Task TheOldNameOfTheRealPageStillWorks()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("AXIOM_REAL_RELEASE_PAGE") == "1", "Set AXIOM_REAL_RELEASE_PAGE=1 to ask GitHub.");
        UpdateSource before = UpdateCheckService.Source;
        try
        {
            UpdateCheckService.Source = new("https://api.github.com/repos/YoMosa2009/Axiom/releases/latest", UpdateReleaseParser.Parse, new Version(1, 17, 0, 0));
            UpdateCheckResult? update = await UpdateCheckService.CheckForUpdateAsync(TestContext.Current.CancellationToken);
            Assert.True(update is { HasPackageAsset: true });
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Axiom-Updater/1.7");
            http.DefaultRequestHeaders.Range = new RangeHeaderValue(0, 15);
            using HttpResponseMessage first = await http.GetAsync(update.PackageDownloadUrl, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            byte[] bytes = await first.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
            TestContext.Current.TestOutputHelper!.WriteLine($"{update.LatestVersionTag} {update.PackageFileName} {update.PackageSizeBytes} deltas {update.DeltaPackages.Count} "
                + $"{update.PackageDownloadUrl} -> {(int)first.StatusCode} {first.RequestMessage!.RequestUri!.Host} {bytes.Length} bytes {Convert.ToHexString(bytes)}");
            Assert.True(bytes is [0x50, 0x4B, 3, 4, ..]);
        }
        finally { UpdateCheckService.Source = before; }
    }
}
