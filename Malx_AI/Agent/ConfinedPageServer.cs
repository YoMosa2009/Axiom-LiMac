using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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
    private readonly HttpListener _listener;
    private readonly string _address;

    public ConfinedPageServer(AgentScope scope)
    {
        // Attachments outside the folder are for reading by the file tools, not for a page to load.
        _scope = scope with { ReadableAttachments = [], ReadableInternal = [] };
        _root = AgentScope.RealPath(scope.RootPath).TrimEnd('/');
        for (int attempt = 1; ; attempt++)
        {
            // HttpListener cannot choose a port itself, and a free one can be taken before it is used.
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            _address = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}{_token}";
            probe.Stop();
            _listener = new HttpListener();
            // Every path, not only the random one, which Answer checks: after a 404 of its own, HttpListener can give the next
            // request on that connection an empty page (a page that asks for /favicon.ico would lose its next file).
            _listener.Prefixes.Add(_address[..^_token.Length] + "/");
            try
            {
                _listener.Start();
                break;
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                _listener.Close();
            }
        }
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
        while (true)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => Answer(context));
        }
    }

    private void Answer(HttpListenerContext context)
    {
        HttpListenerResponse response = context.Response;
        try
        {
            string path = context.Request.Url!.AbsolutePath;
            // A page opened as a file cannot fetch other files; one that only worked here would mislead the agent.
            if (context.Request.HttpMethod != "GET" || context.Request.Headers["Sec-Fetch-Dest"] == "empty" || !path.StartsWith(_token, StringComparison.Ordinal))
                throw new UnauthorizedAccessException();
            string file = _root + "/" + Uri.UnescapeDataString(path[_token.Length..]);
            if (ConfinedFiles.Length(_scope, file) > 64_000_000)
                throw new IOException("Too large for a page.");
            byte[] bytes = ConfinedFiles.ReadAllBytes(_scope, file);
            response.ContentType = Path.GetExtension(file).ToLowerInvariant() switch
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
            response.Headers["Cache-Control"] = "no-store"; // The agent edits the file and opens it again.
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or HttpListenerException)
        {
            try { response.StatusCode = 404; }
            catch (Exception late) when (late is InvalidOperationException or ObjectDisposedException) { }
        }
        finally
        {
            try { response.Close(); }
            catch (Exception ex) when (ex is IOException or HttpListenerException or InvalidOperationException) { }
        }
    }

    public void Dispose() => _listener.Close();
}
