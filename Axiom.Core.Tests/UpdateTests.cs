using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Axiom.Core.Updates;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

public sealed class UpdateTests
{
    private static object Asset(string name, bool digest = true, string host = "https://github.com") => new
    {
        name,
        browser_download_url = $"{host}/{name}",
        size = 100,
        digest = digest ? "sha256:" + new string('a', 64) : null,
    };

    private static object Release(string version, bool prerelease, params object[] assets) =>
        new { tag_name = "v" + version, prerelease, draft = false, body = "- Faster", html_url = "https://github.com/x", assets };

    private static readonly object[] Everything =
    [
        Asset("Axiom-v1.19.0-win-x64-clean.zip"), Asset("AxiomSetup-1.19.0.exe"), Asset("Axiom-v1.19.0-delta-from-v1.18.0.axdelta"),
        Asset("Axiom-Setup-v1.19.0-linux-x64.run"), Asset("Axiom-Setup-v1.19.0-linux-musl-x64.run"), Asset("Axiom-Setup-v1.19.0-osx-arm64.dmg"),
        Asset("Axiom-v1.19.0-linux-x64.tar.gz"), Asset("Axiom-v1.19.0-linux-x64-delta-from-v1.18.0.axdelta"),
        Asset("Axiom-v1.19.0-linux-musl-x64.tar.gz"), Asset("Axiom-v1.19.0-linux-musl-x64-delta-from-v1.18.0.axdelta"),
        Asset("Axiom-v1.19.0-osx-arm64.tar.gz"), Asset("Axiom-v1.19.0-osx-arm64-delta-from-v1.18.0.axdelta"),
    ];

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("linux-musl-x64")]
    [InlineData("osx-arm64")]
    public void EachSystemTakesOnlyItsOwnPackages(string runtime)
    {
        UpdateCheckResult update = PortRelease.Parse(JsonSerializer.Serialize(Release("1.19.0", false, Everything)), new Version(1, 18, 0), runtime, testBuilds: false)!;
        Assert.True(update.IsNewerVersionAvailable);
        Assert.Equal($"Axiom-v1.19.0-{runtime}.tar.gz", update.PackageFileName);
        Assert.Equal($"Axiom-v1.19.0-{runtime}-delta-from-v1.18.0.axdelta", Assert.Single(update.DeltaPackages).Name);
        Assert.NotNull(UpdateDeltaPackage.FindFor(update));
    }

    [Fact]
    public void TheBarNamesTheSizeThatIsReallyDownloaded()
    {
        const long mb = 1024 * 1024;
        object Sized(string name, long size) => new { name, browser_download_url = "https://github.com/" + name, size, digest = "sha256:" + new string('a', 64) };
        string json = JsonSerializer.Serialize(Release("1.19.0", false, Sized("Axiom-v1.19.0-osx-arm64.tar.gz", 318 * mb), Sized("Axiom-v1.19.0-osx-arm64-delta-from-v1.18.0.axdelta", 3 * mb)));
        Assert.Equal("3 MB, only what changed", UpdateController.DownloadSize(PortRelease.Parse(json, new Version(1, 18, 0), "osx-arm64", testBuilds: false)!));
        // From an older version there is no small package.
        Assert.Equal("318 MB", UpdateController.DownloadSize(PortRelease.Parse(json, new Version(1, 17, 0), "osx-arm64", testBuilds: false)!));
    }

    [Fact]
    public void WindowsNeverSeesTheNewPackages()
    {
        UpdateCheckResult all = UpdateReleaseParser.Parse(JsonSerializer.Serialize(Release("1.19.0", false, Everything)), new Version(1, 18, 0))!;
        Assert.Equal("Axiom-v1.19.0-win-x64-clean.zip", all.PackageFileName);
        Assert.Equal("Axiom-v1.19.0-delta-from-v1.18.0.axdelta", Assert.Single(all.DeltaPackages).Name);

        UpdateCheckResult others = UpdateReleaseParser.Parse(JsonSerializer.Serialize(Release("1.19.0", false, Everything[3..])), new Version(1, 18, 0))!;
        Assert.False(others.HasPackageAsset);
        Assert.Empty(others.DeltaPackages);
        // V1.0 to V1.13 took any .zip, .exe or .msi, so none of the new names may end like that.
        Assert.DoesNotContain(Everything[3..], asset => JsonSerializer.Serialize(asset) is var text && (text.Contains(".zip\"") || text.Contains(".exe\"") || text.Contains(".msi\"")));
    }

    [Fact]
    public void AFileWithoutAChecksumOrFromAnUnencryptedAddressIsNotUsed()
    {
        string json = JsonSerializer.Serialize(Release("1.19.0", false,
            Asset("Axiom-v1.19.0-linux-x64.tar.gz", digest: false), Asset("Axiom-v1.19.0-linux-x64.tar.gz", host: "http://example.com"),
            Asset("Axiom-v1.18.9-linux-x64.tar.gz"), Asset("evil-Axiom-v1.19.0-linux-x64.tar.gz")));
        UpdateCheckResult update = PortRelease.Parse(json, new Version(1, 18, 0), "linux-x64", testBuilds: false)!;
        Assert.True(update.IsNewerVersionAvailable);
        Assert.False(update.HasPackageAsset);
    }

    [Fact]
    public void TestBuildsComeOnlyToTestCopies()
    {
        string json = JsonSerializer.Serialize(new[]
        {
            Release("1.18.0.9", true, Asset("Axiom-v1.18.0.9-linux-x64.tar.gz")),
            Release("1.18.0.10", true, Asset("Axiom-v1.18.0.10-linux-x64.tar.gz"), Asset("Axiom-v1.18.0.10-linux-x64-delta-from-v1.18.0.9.axdelta")),
            Release("1.18.0.11", true, Asset("Axiom-v1.18.0.11-osx-arm64.tar.gz")),
        });
        UpdateCheckResult update = PortRelease.Parse(json, new Version(1, 18, 0, 9), "linux-x64", testBuilds: true)!;
        Assert.Equal(new Version(1, 18, 0, 10), update.LatestVersion);
        Assert.NotNull(UpdateDeltaPackage.FindFor(update));
        Assert.False(PortRelease.Parse(json, new Version(1, 18, 0, 10), "linux-x64", testBuilds: true)!.IsNewerVersionAvailable);
        Assert.False(PortRelease.Parse(json, new Version(1, 18, 0, 9), "linux-x64", testBuilds: false)!.IsNewerVersionAvailable);
        Assert.Equal("1.18.0.10", PortRelease.Text(update.LatestVersion));
        Assert.Equal("1.19.0", PortRelease.Text(new Version(1, 19)));
    }

    // ── Staging, with a small made-up program folder ───────────────────────

    private static readonly Version Old = new(1, 18, 0, 1), New = new(1, 18, 0, 2);

    private static string Program(string folder, Version version, params (string Name, string Text)[] files)
    {
        foreach ((string name, string text) in files.Append(("Axiom", "program " + version)))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, name))!);
            File.WriteAllText(Path.Combine(folder, name), text);
        }
        File.WriteAllText(Path.Combine(folder, UpdateApplyService.UpdateManifestFileName),
            $"# version {PortRelease.Text(version)}\n# runtime linux-x64\nAxiom\n{UpdateApplyService.UpdateManifestFileName}\n" + string.Concat(files.Select(file => file.Name + "\n")));
        return folder;
    }

    private static (PortInstall Install, UpdateCheckResult Update, string New, string Work) Prepare()
    {
        string work = TestSetup.NewFolder();
        string installed = Program(Path.Combine(work, "apps", "Axiom"), Old, ("lib/same.so", "same"), ("lib/changed.dll", "one"), ("gone.txt", "old"));
        File.WriteAllText(Path.Combine(installed, "my-notes.txt"), "mine");
        string next = Program(Path.Combine(work, "new", "Axiom"), New, ("lib/same.so", "same"), ("lib/changed.dll", "two"), ("added.txt", "new"));
        return (PortInstall.Find(installed, "linux-x64", Old), new UpdateCheckResult { LatestVersion = New, CurrentVersion = Old, PackageSizeBytes = 1000 }, next, work);
    }

    private static string Pack(string folder, string file)
    {
        using var stream = new GZipStream(File.Create(file), CompressionLevel.Fastest);
        TarFile.CreateFromDirectory(folder, stream, includeBaseDirectory: true);
        return file;
    }

    private static string PackDelta(string next, string file, Dictionary<string, string>? hashes = null, params string[] names)
    {
        hashes ??= Directory.GetFiles(next, "*", SearchOption.AllDirectories).ToDictionary(
            path => Path.GetRelativePath(next, path).Replace('\\', '/'), path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        using ZipArchive zip = ZipFile.Open(file, ZipArchiveMode.Create);
        using (var index = new StreamWriter(zip.CreateEntry(UpdateDeltaPackage.IndexFileName).Open()))
            index.Write(JsonSerializer.Serialize(new { @base = "1.18.0.1", target = "1.18.0.2", files = hashes }));
        foreach (string name in names)
            zip.CreateEntryFromFile(Path.Combine(next, name), name);
        return file;
    }

    private static readonly UpdateDeltaAsset Delta = new(Old, "x.axdelta", "https://github.com/x", "", 10);
    private static readonly string[] Changed = ["Axiom", "lib/changed.dll", "added.txt", UpdateApplyService.UpdateManifestFileName];

    private static void AssertIsNew(StagedUpdate staged, PortInstall install)
    {
        string Read(string name) => File.ReadAllText(Path.Combine(staged.Payload, name));
        Assert.Equal("program 1.18.0.2", Read("Axiom"));
        Assert.Equal("two", Read("lib/changed.dll"));
        Assert.Equal("same", Read("lib/same.so"));
        Assert.Equal("new", Read("added.txt"));
        Assert.Equal("mine", Read("my-notes.txt")); // The user's own file moves along.
        Assert.False(File.Exists(Path.Combine(staged.Payload, "gone.txt")));
        Assert.Equal(install.Parent, Path.GetDirectoryName(staged.Folder)); // The same disk, so that the swap is one step.
        Assert.Equal("program 1.18.0.1", File.ReadAllText(Path.Combine(install.Root, "Axiom")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(Path.Combine(staged.Payload, "Axiom")).HasFlag(UnixFileMode.UserExecute));
            Assert.False(File.GetUnixFileMode(Path.Combine(staged.Payload, "added.txt")).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [Fact]
    public async Task TheFullAndTheSmallPackageGiveTheSameVersion()
    {
        var (install, update, next, work) = Prepare();
        AssertIsNew(await PortUpdater.StageFullAsync(install, update, Pack(next, Path.Combine(work, "full.tar.gz")), default), install);
        AssertIsNew(await PortUpdater.StageDeltaAsync(install, update, Delta, PackDelta(next, Path.Combine(work, "small.axdelta"), null, Changed), default), install);
    }

    [Theory]
    [InlineData("installed file changed")]
    [InlineData("file missing")]
    [InlineData("unlisted file")]
    [InlineData("other base")]
    [InlineData("other target")]
    public async Task ADeltaThatDoesNotFitChangesNothing(string fault)
    {
        var (install, update, next, work) = Prepare();
        if (fault == "installed file changed")
            File.WriteAllText(Path.Combine(install.Root, "lib", "same.so"), "edited");
        if (fault == "unlisted file")
            File.WriteAllText(Path.Combine(next, "extra.txt"), "extra");
        string[] names = fault == "file missing" ? Changed[..2] : Changed;
        string file = PackDelta(next, Path.Combine(work, "small.axdelta"), null, names);
        if (fault == "other target")
            update = new UpdateCheckResult { LatestVersion = new Version(1, 18, 0, 3), CurrentVersion = Old, PackageSizeBytes = 1000 };
        await Assert.ThrowsAnyAsync<Exception>(() => PortUpdater.StageDeltaAsync(install, update, fault == "other base" ? Delta with { BaseVersion = New } : Delta, file, default));
        AssertUntouched(install);
    }

    [Theory]
    [InlineData("unlisted file")]
    [InlineData("missing file")]
    [InlineData("other version")]
    [InlineData("other system")]
    [InlineData("two folders")]
    [InlineData("path outside")]
    [InlineData("link")]
    [InlineData("cut")]
    public async Task ADamagedPackageChangesNothing(string fault)
    {
        var (install, update, next, work) = Prepare();
        string manifest = Path.Combine(next, UpdateApplyService.UpdateManifestFileName), package = Path.Combine(work, "full.tar.gz");
        switch (fault)
        {
            case "unlisted file": File.WriteAllText(Path.Combine(next, "extra.txt"), "extra"); break;
            case "missing file": File.Delete(Path.Combine(next, "added.txt")); break;
            case "other version": File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("1.18.0.2", "1.18.0.3")); break;
            case "other system": File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("linux-x64", "osx-arm64")); break;
        }
        Pack(next, package);
        if (fault is "two folders" or "path outside" or "link")
        {
            using var tar = new TarWriter(new GZipStream(File.Create(package), CompressionLevel.Fastest));
            foreach (string file in Directory.GetFiles(next, "*", SearchOption.AllDirectories))
                tar.WriteEntry(file, "Axiom/" + Path.GetRelativePath(next, file).Replace('\\', '/'));
            tar.WriteEntry(fault switch
            {
                "two folders" => new PaxTarEntry(TarEntryType.RegularFile, "Other/file") { DataStream = new MemoryStream([1]) },
                "path outside" => new PaxTarEntry(TarEntryType.RegularFile, "../../escaped") { DataStream = new MemoryStream([1]) },
                _ => new PaxTarEntry(TarEntryType.SymbolicLink, "Axiom/link") { LinkName = "/etc/passwd" },
            });
        }
        if (fault == "cut")
            File.WriteAllBytes(package, File.ReadAllBytes(package)[..^40]);
        await Assert.ThrowsAnyAsync<Exception>(() => PortUpdater.StageFullAsync(install, update, package, default));
        AssertUntouched(install);
        Assert.Empty(Directory.GetFiles(work, "escaped", SearchOption.AllDirectories));
    }

    private static void AssertUntouched(PortInstall install)
    {
        Assert.Equal("program 1.18.0.1", File.ReadAllText(Path.Combine(install.Root, "Axiom")));
        Assert.Equal("one", File.ReadAllText(Path.Combine(install.Root, "lib", "changed.dll")));
        Assert.Single(Directory.GetFileSystemEntries(install.Parent)); // Nothing half-made is left beside it.
    }

    [Fact]
    public void ACopyThatCannotReplaceItselfSaysWhy()
    {
        string folder = TestSetup.NewFolder();
        Assert.Contains("release package", PortInstall.Find(folder, "linux-x64", Old).Problem());
        var mac = PortInstall.Find("/Applications/Axiom.app/Contents/Resources/app/", "osx-arm64", Old);
        Assert.EndsWith("Axiom.app", mac.Root);
        Assert.Contains("Applications folder", new PortInstall("/private/var/folders/x/AppTranslocation/1/d/Axiom.app", "osx-arm64", Old).Problem());
    }
}
