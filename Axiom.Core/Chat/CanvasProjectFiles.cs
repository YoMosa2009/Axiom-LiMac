using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Malx_AI.Agent;

namespace Axiom.Core.Chat;

/// <summary>
/// Puts the scripts, styles, pictures and models that lie beside a project's web page into the page itself. The Windows
/// app gives its web view that folder as a site; here the Canvas loads nothing at all, so what the page needs comes along.
/// </summary>
public static class CanvasProjectFiles
{
    private const long MaxFile = 12_000_000, MaxTotal = 40_000_000;
    private const string ModulePrefix = "axiom-file/";

    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".js"] = "text/javascript", [".mjs"] = "text/javascript", [".css"] = "text/css", [".json"] = "application/json", [".txt"] = "text/plain", [".csv"] = "text/csv",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp", [".svg"] = "image/svg+xml",
        [".ico"] = "image/x-icon", [".woff"] = "font/woff", [".woff2"] = "font/woff2", [".ttf"] = "font/ttf", [".otf"] = "font/otf",
        [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".ogg"] = "audio/ogg", [".mp4"] = "video/mp4", [".webm"] = "video/webm",
        [".glb"] = "model/gltf-binary", [".gltf"] = "model/gltf+json", [".obj"] = "text/plain", [".mtl"] = "text/plain", [".stl"] = "application/octet-stream",
        [".bin"] = "application/octet-stream", [".glsl"] = "text/plain", [".vert"] = "text/plain", [".frag"] = "text/plain", [".xml"] = "text/xml",
    };

    private static readonly Regex Element = new(
        @"<!--[\s\S]*?-->|<(?<tag>script|style)\b(?<attributes>(?:[^>""']|""[^""]*""|'[^']*')*)>(?<body>[\s\S]*?)</\k<tag>\s*>"
        + @"|<(?<tag>link|img|source|video|audio|track|image|input)\b(?<attributes>(?:[^>""']|""[^""]*""|'[^']*')*)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Address = new(
        @"(?<lead>\s(?<name>src|poster|(?:xlink:)?href)\s*=\s*)(?:""(?<url>[^""]*)""|'(?<url>[^']*)'|(?<url>[^\s""'>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StyleAddress = new(
        @"(?<lead>@import\s+)(?<q>[""'])(?<url>[^""'\r\n]+)\k<q>|url\(\s*(?<q>[""']?)(?<url>[^""')\r\n]+)\k<q>\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Specifier = new(
        @"(?<lead>\bfrom\s*|\bimport\s*\(\s*|\bimport\s+)(?<q>[""'])(?<name>[^""'\r\n]+)\k<q>", RegexOptions.Compiled);

    private static readonly Regex FileName = new(@"(?<q>[""'`])(?<name>[^""'`\r\n<>]{1,200}\.[A-Za-z0-9]{2,5})\k<q>", RegexOptions.Compiled);
    private static readonly Regex ImportMap = new(
        @"(?<open><script\b[^>]*type\s*=\s*[""']?importmap[""']?[^>]*>)(?<json>[\s\S]*?)(?<close></script\s*>)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <param name="folder">The folder of the page. Nothing outside it, and nothing hidden in it, is read.</param>
    public static string Inline(string html, string folder)
    {
        string root = Real(folder);
        return Directory.Exists(root) ? new Page(root).Inline(html) : html;
    }

    // Windows only runs the tests of this.
    private static string Real(string path) => OperatingSystem.IsWindows() ? Path.GetFullPath(path).Replace('\\', '/') : AgentScope.RealPath(path);

    private sealed class Page(string root)
    {
        private readonly SortedDictionary<string, string> _modules = new(StringComparer.Ordinal);
        private readonly HashSet<string> _libraries = new(StringComparer.Ordinal);
        private readonly StringBuilder _scripts = new();
        private long _total;

        public string Inline(string html)
        {
            html = Element.Replace(html, Replace);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            // Files that only a script asks for: textures, models, data.
            foreach (string name in FileName.Matches(_scripts.ToString()).Select(match => match.Groups["name"].Value).Distinct())
                if (Data(name, "") is { } data)
                    files[name] = data;
            var added = new StringBuilder();
            if (files.Count > 0)
                added.Append("<script>").Append(AnswerScript(files)).Append("</script>");
            // The library step looks for what a page imports; modules that are now data would hide it.
            if (_libraries.Count > 0)
                added.Append("<!-- ").Append(string.Concat(_libraries.Select(name => $"import {JsonSerializer.Serialize(name)}; "))).Append("-->");
            if (_modules.Count > 0)
                html = AddImports(html, added);
            return added.Length == 0 ? html : CanvasLibraries.InsertFirst(html, added.ToString());
        }

        private string Replace(Match match)
        {
            string tag = match.Groups["tag"].Value.ToLowerInvariant(), attributes = match.Groups["attributes"].Value;
            if (tag.Length == 0)
                return match.Value;
            Group body = match.Groups["body"];
            if (tag == "style")
                return $"<style{attributes}>{Style(body.Value, "", 0)}</style>";
            if (tag == "script")
            {
                bool module = Regex.IsMatch(attributes, @"\stype\s*=\s*[""']?module", RegexOptions.IgnoreCase);
                Match source = Address.Matches(attributes).FirstOrDefault(found => found.Groups["name"].Value.Equals("src", StringComparison.OrdinalIgnoreCase)) ?? Match.Empty;
                if (!source.Success)
                {
                    if (Regex.IsMatch(attributes, @"\stype\s*=\s*[""']?importmap", RegexOptions.IgnoreCase))
                        return match.Value;
                    _scripts.AppendLine(body.Value);
                    return module ? $"<script{attributes}>{Module(body.Value, "")}</script>" : match.Value;
                }
                string address = source.Groups["url"].Value;
                if (Text(address, "", out string folder) is not { } code)
                    return match.Value;
                _scripts.AppendLine(code);
                string rest = attributes.Remove(source.Index, source.Length);
                return module
                    ? $"<script{rest}>{EscapeScript(Module(code, folder))}</script>"
                    // As an address, so that "defer" keeps its meaning.
                    : $"<script{rest} src=\"{DataAddress("text/javascript", Encoding.UTF8.GetBytes(code))}\"></script>";
            }
            string replaced = Address.Replace(attributes, found =>
            {
                string name = found.Groups["name"].Value;
                if (name.EndsWith("href", StringComparison.OrdinalIgnoreCase) && tag is not ("link" or "image"))
                    return found.Value;
                return Data(found.Groups["url"].Value, "") is { } data ? $"{found.Groups["lead"].Value}\"{data}\"" : found.Value;
            });
            return "<" + match.Groups["tag"].Value + replaced + ">";
        }

        /// <summary>A module's own imports by names that the page's import map answers.</summary>
        private string Module(string code, string folder) => Specifier.Replace(code, match =>
        {
            string name = match.Groups["name"].Value;
            if (!name.StartsWith('.') && !name.StartsWith('/'))
            {
                _libraries.Add(name);
                return match.Value;
            }
            if (Text(name, folder, out string inner) is not { } imported || Find(name, folder) is not { } file)
                return match.Value;
            string key = ModulePrefix + Path.GetRelativePath(root, file).Replace('\\', '/');
            if (_modules.TryAdd(key, string.Empty)) // before its own imports: two modules may import each other
            {
                _scripts.AppendLine(imported);
                _modules[key] = DataAddress("text/javascript", Encoding.UTF8.GetBytes(Module(imported, inner)));
            }
            return match.Groups["lead"].Value + JsonSerializer.Serialize(key);
        });

        private string Style(string css, string folder, int depth) => StyleAddress.Replace(css, match =>
            depth < 5 && Data(match.Groups["url"].Value, folder, depth + 1) is { } data ? $"{match.Groups["lead"].Value}url(\"{data}\")" : match.Value);

        private string AddImports(string html, StringBuilder added)
        {
            bool merged = false;
            html = ImportMap.Replace(html, match =>
            {
                if (merged)
                    return match.Value;
                try
                {
                    var map = System.Text.Json.Nodes.JsonNode.Parse(match.Groups["json"].Value)!.AsObject();
                    if (map["imports"] is not System.Text.Json.Nodes.JsonObject imports)
                        map["imports"] = imports = [];
                    foreach ((string name, string data) in _modules)
                        imports[name] = data;
                    merged = true;
                    return match.Groups["open"].Value + EscapeScript(map.ToJsonString()) + match.Groups["close"].Value;
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException)
                {
                    return match.Value;
                }
            });
            if (!merged)
                added.Insert(0, "<script type=\"importmap\">" + EscapeScript(JsonSerializer.Serialize(new { imports = _modules })) + "</script>");
            return html;
        }

        private string? Text(string address, string folder, out string inner)
        {
            inner = "";
            if (Find(address, folder) is not { } file || Read(file) is not { } bytes)
                return null;
            inner = Path.GetDirectoryName(Path.GetRelativePath(root, file)) ?? "";
            return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        }

        private string? Data(string address, string folder, int depth = 0)
        {
            if (Find(address, folder) is not { } file)
                return null;
            string type = Types[Path.GetExtension(file)];
            if (type == "text/css")
                return Text(address, folder, out string inner) is { } css ? DataAddress(type, Encoding.UTF8.GetBytes(Style(css, inner, depth))) : null;
            return Read(file) is { } bytes ? DataAddress(type, bytes) : null;
        }

        /// <summary>The file an address in the page means, when it lies in the page's folder and is of a known kind.</summary>
        private string? Find(string address, string folder)
        {
            string path = address.Trim().Split('?', '#')[0];
            if (path.Length == 0 || path.StartsWith("//", StringComparison.Ordinal) || Regex.IsMatch(path, "^[A-Za-z][A-Za-z0-9+.-]*:") || path.Contains('\\'))
                return null;
            try
            {
                path = Uri.UnescapeDataString(path);
                string full = Path.GetFullPath(path.StartsWith('/') ? Path.Combine(root, path.TrimStart('/')) : Path.Combine(root, folder, path));
                if (!Types.ContainsKey(Path.GetExtension(full)) || !File.Exists(full))
                    return null;
                full = Real(full); // a link may point anywhere
                return AgentScope.Within(root, full) && Types.ContainsKey(Path.GetExtension(full))
                    && !Path.GetRelativePath(root, full).Split('/', '\\').Any(part => part.StartsWith('.')) ? full : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        private byte[]? Read(string file)
        {
            try
            {
                long length = new FileInfo(file).Length;
                if (length > MaxFile || _total + length > MaxTotal)
                    return null;
                _total += length;
                return File.ReadAllBytes(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    // Scripts load files with fetch, XMLHttpRequest, or by giving an address to a picture or a sound.
    private static string AnswerScript(Dictionary<string, string> files) =>
        "(function(){var a=" + EscapeScript(JsonSerializer.Serialize(files)) + ";function r(u){u=String(u);if(a[u])return a[u];var s=u.replace(/^\\.\\//,'');return a[s]||a['./'+s]||u;}"
        + "var f=window.fetch;window.fetch=function(i,o){return f.call(window,i&&i.url?i:r(i),o);};"
        + "var x=XMLHttpRequest.prototype.open;XMLHttpRequest.prototype.open=function(){arguments[1]=r(arguments[1]);return x.apply(this,arguments);};"
        + "[HTMLImageElement,HTMLMediaElement,HTMLSourceElement].forEach(function(t){var d=Object.getOwnPropertyDescriptor(t.prototype,'src');"
        + "Object.defineProperty(t.prototype,'src',{get:d.get,set:function(v){d.set.call(this,r(v));},configurable:true,enumerable:true});});"
        + "var A=window.Audio;window.Audio=function(u){return u===undefined?new A():new A(r(u));};window.Audio.prototype=A.prototype;})();";

    private static string DataAddress(string type, byte[] bytes) => $"data:{type}{(type.StartsWith("text/", StringComparison.Ordinal) ? ";charset=utf-8" : "")};base64,{Convert.ToBase64String(bytes)}";
    private static string EscapeScript(string code) => code.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
}
