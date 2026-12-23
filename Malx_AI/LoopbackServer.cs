using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Malx_AI;

/// <summary>
/// A small web server that only this computer reaches: for the end of a sign-in in the browser, and for local pages in the
/// background browser. HttpListener is not used, because it looks up the computer's own name first: on a Mac that name ends
/// in .local, so macOS asked whether Axiom may find devices on the local network, and the start took half a minute.
/// </summary>
internal sealed class LoopbackServer : IDisposable
{
    private const int LongestHead = 32 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _closed = new();
    private readonly Channel<LoopbackRequest> _requests = Channel.CreateUnbounded<LoopbackRequest>();

    /// <summary>Port 0 takes a free one. A port that is in use throws SocketException.</summary>
    public LoopbackServer(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        if (OperatingSystem.IsWindows())
            _listener.ExclusiveAddressUse = true; // Otherwise another program could listen at the same place.
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    /// <summary>The next request, or null once the server is closed.</summary>
    public async Task<LoopbackRequest?> NextAsync(CancellationToken token)
    {
        while (await _requests.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            if (_requests.Reader.TryRead(out LoopbackRequest? request))
                return request;
        return null;
    }

    /// <summary>The next request for this path; every other one, such as for the page's icon, gets a 404.</summary>
    public async Task<LoopbackRequest?> NextAsync(string path, CancellationToken token)
    {
        while (await NextAsync(token).ConfigureAwait(false) is { } request)
        {
            if (request.Method == "GET" && request.Url.AbsolutePath.TrimEnd('/') == path.TrimEnd('/'))
                return request;
            await request.AnswerAsync(404).ConfigureAwait(false);
        }
        return null;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_closed.Token).ConfigureAwait(false);
                // Browsers open spare connections and say nothing on them, so none may hold up the next.
                _ = Task.Run(() => ReadAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            _requests.Writer.TryComplete();
        }
    }

    private async Task ReadAsync(TcpClient client)
    {
        LoopbackRequest? request = null;
        try
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            patience.CancelAfter(Patience);
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            var head = new byte[LongestHead];
            int length = 0, end = -1;
            while (end < 0 && length < head.Length)
            {
                int read = await stream.ReadAsync(head.AsMemory(length), patience.Token).ConfigureAwait(false);
                if (read == 0)
                    return;
                length += read;
                end = head.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            }
            if (end >= 0)
                request = LoopbackRequest.Parse(Encoding.Latin1.GetString(head, 0, end), Port, client);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            if (request == null || !_requests.Writer.TryWrite(request))
                client.Dispose();
        }
    }

    public void Dispose()
    {
        if (_closed.IsCancellationRequested)
            return;
        _closed.Cancel();
        _listener.Stop();
        _requests.Writer.TryComplete();
        while (_requests.Reader.TryRead(out LoopbackRequest? request))
            request.Dispose();
    }
}

/// <summary>One request to a <see cref="LoopbackServer"/>. Its connection ends with the answer.</summary>
internal sealed class LoopbackRequest : IDisposable
{
    private readonly TcpClient _client;
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    private LoopbackRequest(string method, Uri url, TcpClient client) => (Method, Url, _client) = (method, url, client);

    public string Method { get; }
    public Uri Url { get; }

    public string? Header(string name) => _headers.GetValueOrDefault(name);

    /// <summary>A value of the address, or null when it is not there.</summary>
    public string? Query(string name)
    {
        foreach (string part in Url.Query.TrimStart('?').Split('&'))
        {
            string[] pair = part.Split('=', 2);
            if (pair.Length == 2 && WebUtility.UrlDecode(pair[0]) == name)
                return WebUtility.UrlDecode(pair[1]);
        }
        return null;
    }

    internal static LoopbackRequest? Parse(string head, int port, TcpClient client)
    {
        string[] lines = head.Split("\r\n");
        string[] first = lines[0].Split(' ');
        if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || !first[1].StartsWith('/')
            || !Uri.TryCreate($"http://127.0.0.1:{port}{first[1]}", UriKind.Absolute, out Uri? url) || url.Host != "127.0.0.1" || url.Port != port)
            return null;
        var request = new LoopbackRequest(first[0], url, client);
        foreach (string line in lines[1..])
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
                request._headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return request;
    }

    /// <summary>Sends the answer and ends the connection. A browser that has gone away is not an error.</summary>
    public async Task AnswerAsync(int status, string contentType = "text/plain; charset=utf-8", byte[]? body = null)
    {
        body ??= [];
        string reason = status switch { 200 => "OK", 400 => "Bad Request", _ => "Not Found" };
        // no-store: the agent changes a file and opens it again.
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            NetworkStream stream = _client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), patience.Token).ConfigureAwait(false);
            await stream.WriteAsync(body, patience.Token).ConfigureAwait(false);
            _client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose() => _client.Dispose();
}
