using System.Text.Json;
using System.Text.RegularExpressions;
using Malx_AI;

namespace Axiom.Core.Updates;

/// <summary>
/// Finds the Linux or macOS package on a GitHub release. The names end in .tar.gz and put the system between the version
/// and "delta", so that no Windows updater, old or new, can pick one of them; and only an exact name is accepted here.
/// </summary>
internal static partial class PortRelease
{
    public const string PublicFeed = "https://api.github.com/repos/YoMosa2009/Axiom-Harness/releases/latest";
    /// <summary>Unfinished builds of the Linux and macOS edition, only for copies built with TestBuild=true.</summary>
    public const string TestFeed = "https://api.github.com/repos/YoMosa2009/Axiom-LiMac/releases?per_page=30";

    [GeneratedRegex(@"^Axiom-v(?<to>\d+(?:\.\d+){1,3})-(?<runtime>[a-z0-9]+(?:-[a-z0-9]+)+)(?:\.tar\.gz|-delta-from-v(?<from>\d+(?:\.\d+){1,3})\.axdelta)$")]
    private static partial Regex AssetName();

    public static string PackageName(Version version, string runtime) => $"Axiom-v{Text(version)}-{runtime}.tar.gz";

    /// <summary>Three numbers, or four for a test build.</summary>
    public static string Text(Version version)
    {
        Version full = UpdateReleaseParser.NormalizeVersion(version);
        return full.Revision > 0 ? full.ToString(4) : full.ToString(3);
    }

    /// <summary>
    /// Reads one release or a list of them. Prereleases count only for test builds. In a list, releases without a
    /// package for this system are passed over; an answer with nothing usable means "up to date".
    /// </summary>
    public static UpdateCheckResult? Parse(string json, Version installed, string runtime, bool testBuilds)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        installed = UpdateReleaseParser.NormalizeVersion(installed);
        if (root.ValueKind == JsonValueKind.Object)
            return Read(root, installed, runtime, testBuilds);
        if (root.ValueKind != JsonValueKind.Array)
            return null;
        return root.EnumerateArray().Select(release => Read(release, installed, runtime, testBuilds))
            .OfType<UpdateCheckResult>().Where(release => release.HasPackageAsset).MaxBy(release => release.LatestVersion)
            ?? new UpdateCheckResult { LatestVersion = installed, CurrentVersion = installed };
    }

    private static UpdateCheckResult? Read(JsonElement release, Version installed, string runtime, bool testBuilds)
    {
        string tag = String(release, "tag_name");
        if (True(release, "draft") || (True(release, "prerelease") && !testBuilds) || !UpdateReleaseParser.TryParseVersionTag(tag, out Version version))
            return null;
        (string Name, string Url, string Hash, long Size)? package = null;
        var deltas = new List<UpdateDeltaAsset>();
        if (release.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string name = String(asset, "name"), url = String(asset, "browser_download_url"), digest = String(asset, "digest");
                Match match = AssetName().Match(name);
                // Without GitHub's own checksum a file is not used at all.
                if (!match.Success || match.Groups["runtime"].Value != runtime || !IsSafe(url) || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                    || UpdateReleaseParser.NormalizeVersion(Version.Parse(match.Groups["to"].Value)) != version)
                    continue;
                long size = asset.TryGetProperty("size", out JsonElement value) && value.TryGetInt64(out long bytes) ? bytes : 0;
                if (match.Groups["from"].Success)
                    deltas.Add(new(UpdateReleaseParser.NormalizeVersion(Version.Parse(match.Groups["from"].Value)), name, url, digest[7..].Trim(), size));
                else
                    package = (name, url, digest[7..].Trim(), size);
            }
        string notes = String(release, "body");
        return new UpdateCheckResult
        {
            LatestVersionTag = tag.Trim(),
            LatestVersion = version,
            CurrentVersion = installed,
            ReleasePageUrl = String(release, "html_url"),
            ReleaseNotes = notes,
            ReleaseSummary = UpdateReleaseParser.BuildReleaseSummary(notes),
            PublishedAt = DateTimeOffset.TryParse(String(release, "published_at"), out DateTimeOffset published) ? published : null,
            PackageDownloadUrl = package?.Url ?? string.Empty,
            PackageFileName = package?.Name ?? string.Empty,
            PackageSha256 = package?.Hash ?? string.Empty,
            PackageSizeBytes = package?.Size ?? 0,
            PackageKind = package == null ? UpdatePackageKind.None : UpdatePackageKind.Zip,
            IsNewerVersionAvailable = version > installed,
            DeltaPackages = deltas,
        };
    }

    /// <summary>Encrypted downloads only. This computer itself is allowed, for tests with a local server.</summary>
    private static bool IsSafe(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? address) && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback));

    private static string String(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static bool True(JsonElement element, string name) => element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
}
