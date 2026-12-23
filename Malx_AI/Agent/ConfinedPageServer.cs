using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Malx_AI.Agent;

/// <summary>
/// Linux and macOS with a folder scope: a local page reaches the background browser over loopback instead of file:. That
/// browser runs outside the sandbox, so it may only get what ConfinedFiles lets through: no file: address, "../" or link
/// leads out of the project folder. A random part in the address keeps other programs from guessing it.
/// </summary>
internal sealed class ConfinedPageServer : IDisposable
{
    private readonly AgentScope _scope;
    private readonly string _root;
    private readonly string _token = "/" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "/";
    private readonly LoopbackServer _server = new();
    private readonly string _address;

    public ConfinedPageServer(AgentScope scope)
    {
        // Attachments outside the folder are for reading by the file tools, not for a page to load.
        _scope = scope with { ReadableAttachments = [], ReadableInternal = [] };
        _root = AgentScope.RealPath(scope.RootPath).TrimEnd('/');
        _address = $"http://127.0.0.1:{_server.Port}{_token}";
        _ = Task.Run(AcceptAsync);
    }

    /// <summary>The address of a file: page inside the project.</summary>
    public string Address(Uri file)
    {
        string real = AgentScope.RealPath(file.LocalPath);
        if (!AgentScope.Within(_root, real))
            throw new ArgumentException("The page is outside the selected local project scope.");
        return _address + string.Join('/', real[_root.Length..].TrimStart('/').Split('/').Select(Uri.EscapeDataString)) + file.Query + file.Fragment;
    }

    /// <summary>The text with these addresses written as the file: addresses they stand for.</summary>
    public string Shown(string text) => text.Replace(_address, new Uri(_root + "/").AbsoluteUri, StringComparison.Ordinal);

    private async Task AcceptAsync()
    {
        while (await _server.NextAsync(CancellationToken.None).ConfigureAwait(false) is { } request)
            _ = Task.Run(() => AnswerAsync(request));
    }

    private async Task AnswerAsync(LoopbackRequest request)
    {
        try
        {
            string path = request.Url.AbsolutePath;
            // A page opened as a file cannot fetch other files; one that only worked here would mislead the agent.
            if (request.Method != "GET" || request.Header("Sec-Fetch-Dest") == "empty" || !path.StartsWith(_token, StringComparison.Ordinal))
                throw new UnauthorizedAccessException();
            string file = _root + "/" + Uri.UnescapeDataString(path[_token.Length..]);
            if (ConfinedFiles.Length(_scope, file) > 64_000_000)
                throw new IOException("Too large for a page.");
            byte[] bytes = ConfinedFiles.ReadAllBytes(_scope, file);
            string type = Path.GetExtension(file).ToLowerInvariant() switch
            {
                ".html" or ".htm" => "text/html; charset=utf-8",
                ".js" or ".mjs" => "text/javascript; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".json" => "application/json",
                ".svg" => "image/svg+xml",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".ico" => "image/x-icon",
                ".pdf" => "application/pdf",
                ".wasm" => "application/wasm",
                ".woff" => "font/woff",
                ".woff2" => "font/woff2",
                ".ttf" => "font/ttf",
                ".mp3" => "audio/mpeg",
                ".mp4" => "video/mp4",
                ".webm" => "video/webm",
                _ => "application/octet-stream",
            };
            await request.AnswerAsync(200, type, bytes).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await request.AnswerAsync(404).ConfigureAwait(false);
        }
    }

    public void Dispose() => _server.Dispose();
}
