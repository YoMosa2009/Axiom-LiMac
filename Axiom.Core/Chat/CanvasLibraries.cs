using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Malx_AI;

namespace Axiom.Core.Chat;

/// <summary>
/// Puts the bundled three.js files into a page itself. The Windows app answers the CDN addresses a model writes from
/// disk; WebKit on Linux and macOS has no such hook common to both, so the page gets the files inline and as
/// data: modules, and the canvas never needs a network source at all.
/// </summary>
public static class CanvasLibraries
{
    private const string LibraryPrefix = "axiom-lib/";

    private static readonly Regex ScriptWithSource = new(
        @"<script\b(?<before>[^>]*?)\ssrc\s*=\s*(?<q>[""']?)(?<src>https?://[^""'\s>]+)\k<q>(?<after>[^>]*)>(?<body>[\s\S]*?)</script\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ImportMap = new(
        @"<script\b[^>]*type\s*=\s*[""']?importmap[""']?[^>]*>(?<json>[\s\S]*?)</script\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Specifier = new(
        @"(?<lead>\bfrom\s*|\bimport\s*\(\s*|\bimport\s+)(?<q>[""'])(?<name>[^""'\r\n]+)\k<q>",
        RegexOptions.Compiled);

    private static readonly Regex JsonAsset = new(@"https?://[^\s""'<>`)]+\.json", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DefaultExport = new(@"\bexport\s+default\b|\bas\s+default\b", RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, string?> Files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The bundled file's text, or null when it is not shipped.</summary>
    private static string? Read(string assetFolder, string relative)
    {
        string root = Path.GetFullPath(Path.Combine(assetFolder, "Assets", "vendor", "three"));
        return Files.GetOrAdd(root + "|" + relative, _ =>
        {
            try
            {
                string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
                return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(full)
                    ? File.ReadAllText(full)
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        });
    }

    /// <summary>The page with its library addresses answered from the bundled copies.</summary>
    public static string Inline(string html, string assetFolder)
    {
        html = ScriptWithSource.Replace(html, match =>
        {
            if (ArtifactLibraries.ResolveVendorPath(match.Groups["src"].Value) is not { } path || Read(assetFolder, path) is not { } code)
                return match.Value;
            string attributes = match.Groups["before"].Value + match.Groups["after"].Value;
            // A module keeps its address and is answered by the import map below.
            return Regex.IsMatch(attributes, @"type\s*=\s*[""']?module", RegexOptions.IgnoreCase)
                ? $"<script{attributes}>import {JsonSerializer.Serialize(match.Groups["src"].Value)};</script>"
                : $"<script{attributes}>{EscapeScript(code)}</script>";
        });
        html = InlineModules(html, assetFolder);
        return InlineJsonAssets(html, assetFolder);
    }

    private static string InlineModules(string html, string assetFolder)
    {
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match map in ImportMap.Matches(html))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(map.Groups["json"].Value);
                if (document.RootElement.TryGetProperty("imports", out JsonElement imports) && imports.ValueKind == JsonValueKind.Object)
                    foreach (JsonProperty entry in imports.EnumerateObject())
                        if (entry.Value.ValueKind == JsonValueKind.String)
                            written[entry.Name] = entry.Value.GetString()!;
            }
            catch (JsonException)
            {
                // The page's own import map is broken; the engine says so when it runs.
            }
        }

        // Every name the page imports, with what the page's map makes of it.
        var wanted = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in Specifier.Matches(html).Select(match => match.Groups["name"].Value).Concat(written.Keys))
        {
            if (name.EndsWith('/'))
                continue;
            string target = written.TryGetValue(name, out string? exact) ? exact
                : written.Keys.Where(key => key.EndsWith('/') && name.StartsWith(key, StringComparison.Ordinal))
                    .OrderByDescending(key => key.Length)
                    .Select(key => written[key] + name[key.Length..]).FirstOrDefault() ?? name;
            string? path = ArtifactLibraries.ResolveVendorPath(target)
                ?? (name == "three" ? ArtifactLibraries.ResolveVendorPath(ArtifactLibraries.ThreeModuleUrl)
                    : name.StartsWith("three/addons/", StringComparison.Ordinal)
                        ? ArtifactLibraries.ResolveVendorPath(ArtifactLibraries.ThreeAddonsUrl + name["three/addons/".Length..])
                        : null);
            if (path != null && Read(assetFolder, path) != null)
                wanted[name] = path;
        }
        if (wanted.Count == 0)
            return html;

        var imported = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in wanted.Values.Distinct())
            AddModule(path, assetFolder, imported, added);
        foreach ((string name, string path) in wanted)
        {
            // A small module that passes the library on, so that every name is the same copy.
            string key = JsonSerializer.Serialize(LibraryPrefix + path);
            string alias = $"export * from {key};" + (DefaultExport.IsMatch(Read(assetFolder, path)!) ? $"export {{ default }} from {key};" : string.Empty);
            imported[name] = "data:text/javascript," + Uri.EscapeDataString(alias);
        }
        // The rest of the page's own map stays, without the addresses that could only be blocked.
        foreach ((string name, string target) in written)
            if (!target.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                imported.TryAdd(name, target);

        string block = "<script type=\"importmap\">" + EscapeScript(JsonSerializer.Serialize(new { imports = imported })) + "</script>";
        html = ImportMap.Replace(html, string.Empty);
        return InsertFirst(html, block);
    }

    private static void AddModule(string path, string assetFolder, SortedDictionary<string, string> imports, HashSet<string> added)
    {
        if (!added.Add(path) || Read(assetFolder, path) is not { } code)
            return;
        code = Specifier.Replace(code, match =>
        {
            string name = match.Groups["name"].Value;
            string? target = name.StartsWith('.')
                ? new Uri(new Uri("http://lib/" + path), name).AbsolutePath.TrimStart('/')
                : name == "three" ? "r160/build/three.module.js"
                : name.StartsWith("three/addons/", StringComparison.Ordinal) ? "r160/examples/jsm/" + name["three/addons/".Length..]
                : null;
            if (target == null || Read(assetFolder, target) == null)
                return match.Value;
            AddModule(target, assetFolder, imports, added);
            return match.Groups["lead"].Value + JsonSerializer.Serialize(LibraryPrefix + target);
        });
        imports[LibraryPrefix + path] = "data:text/javascript;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(code));
    }

    /// <summary>Fonts for TextGeometry are read with fetch or XMLHttpRequest, so those are answered too.</summary>
    private static string InlineJsonAssets(string html, string assetFolder)
    {
        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string url in JsonAsset.Matches(html).Select(match => match.Value).Distinct())
            if (ArtifactLibraries.ResolveVendorPath(url) is { } path && Read(assetFolder, path) is { } json)
                assets[url] = "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        if (assets.Count == 0)
            return html;
        return InsertFirst(html, "<script>(function(){var a=" + EscapeScript(JsonSerializer.Serialize(assets)) + ";"
            + "var f=window.fetch;window.fetch=function(i,o){var u=i&&i.url?i.url:String(i);return a[u]?f.call(window,a[u]):f.call(window,i,o);};"
            + "var x=XMLHttpRequest.prototype.open;XMLHttpRequest.prototype.open=function(m,u){if(a[u])arguments[1]=a[u];return x.apply(this,arguments);};})();</script>");
    }

    /// <summary>Script text that cannot end its own element.</summary>
    private static string EscapeScript(string code) => code.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);

    /// <summary>Right after the head opens, or before the page when it has none.</summary>
    internal static string InsertFirst(string html, string block)
    {
        Match head = Regex.Match(html, @"<head\b[^>]*>", RegexOptions.IgnoreCase);
        if (head.Success)
            return html.Insert(head.Index + head.Length, block);
        Match open = Regex.Match(html, @"<!DOCTYPE[^>]*>(\s*<html\b[^>]*>)?|<html\b[^>]*>", RegexOptions.IgnoreCase);
        return open.Success ? html.Insert(open.Index + open.Length, block) : block + html;
    }
}
