using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Axiom.Core.Tests;

/// <summary>An OpenAI-compatible server on this computer. Replies to each streamed request with the next script entry.</summary>
internal sealed class FakeChatServer : IDisposable
{
    private readonly HttpListener _listener;
    private readonly Queue<Reply> _replies;

    public sealed record Reply(string[] Chunks, string Finish = "stop", int Status = 200, bool HangAfterChunks = false,
        (string Name, string Arguments)[]? Calls = null);

    public static Reply Call(string name, string arguments) => new([], "tool_calls", Calls: [(name, arguments)]);

    public FakeChatServer(params Reply[] replies)
    {
        _replies = new(replies);
        (_listener, string address) = Listen();
        Url = address + "v1";
        _ = Task.Run(ServeAsync);
    }

    /// <summary>A started listener and its address. A free port can be taken before it is used, so it tries a few.</summary>
    public static (HttpListener Listener, string Address) Listen()
    {
        for (int attempt = 1; ; attempt++)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            string address = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            probe.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add(address);
            try
            {
                listener.Start();
                return (listener, address);
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                listener.Close();
            }
        }
    }

    public string Url { get; }
    public List<JsonElement> Requests { get; } = [];

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
            _ = Task.Run(() => AnswerAsync(context));
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            // The app also asks what kind of server this is; those questions get no answer.
            if (context.Request.Url?.AbsolutePath != "/v1/chat/completions")
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                return;
            }
            Reply reply;
            bool stream = true;
            using (JsonDocument body = await JsonDocument.ParseAsync(context.Request.InputStream))
                lock (Requests)
                {
                    Requests.Add(body.RootElement.Clone());
                    stream = !body.RootElement.TryGetProperty("stream", out JsonElement wanted) || wanted.GetBoolean();
                    reply = _replies.TryDequeue(out Reply? next) ? next : new Reply([], Status: 400);
                }
            context.Response.StatusCode = reply.Status;
            if (!stream)
            {
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = string.Concat(reply.Chunks) }, finish_reason = reply.Finish } }
                }));
                context.Response.Close();
                return;
            }
            context.Response.ContentType = "text/event-stream";
            foreach (string chunk in reply.Chunks)
                await SendAsync(context, new { choices = new[] { new { index = 0, delta = new { content = chunk }, finish_reason = (string?)null } } });
            if (reply.Calls is { } calls)
                await SendAsync(context, new
                {
                    choices = new[] { new { index = 0, finish_reason = (string?)null, delta = new
                    {
                        tool_calls = calls.Select((call, index) => new { index, id = $"call_{Requests.Count}_{index}", type = "function", function = new { name = call.Name, arguments = call.Arguments } })
                    } } }
                });
            if (reply.HangAfterChunks)
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                return;
            }
            await SendAsync(context, new { choices = new[] { new { index = 0, delta = new { }, finish_reason = reply.Finish } } });
            await context.Response.OutputStream.WriteAsync("data: [DONE]\n\n"u8.ToArray());
            context.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { }
    }

    private static async Task SendAsync(HttpListenerContext context, object chunk)
    {
        await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("data: " + JsonSerializer.Serialize(chunk) + "\n\n"));
        await context.Response.OutputStream.FlushAsync();
    }

    public void Dispose() => _listener.Close();
}
