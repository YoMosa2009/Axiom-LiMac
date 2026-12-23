using System.Net;
using System.Net.Sockets;
using System.Text;
using Malx_AI;
using Xunit;

namespace Axiom.Core.Tests;

public class LoopbackServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASilentConnectionAndOtherPathsDoNotHoldUpTheOneThatCounts()
    {
        using var server = new LoopbackServer();
        using var silent = new TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, server.Port, Token); // As browsers do.
        using var web = new HttpClient();
        string root = $"http://127.0.0.1:{server.Port}";
        Task<HttpResponseMessage> icon = web.GetAsync(root + "/favicon.ico", Token);
        Task<LoopbackRequest?> next = server.NextAsync("/oauth2/callback/", Token);
        Assert.Equal(HttpStatusCode.NotFound, (await icon).StatusCode);

        Task<HttpResponseMessage> back = web.GetAsync(root + "/oauth2/callback/?code=4%2F0A%2Bb+c&state=x%3Dy&error", Token);
        LoopbackRequest request = (await next)!;
        Assert.Equal(("4/0A+b c", "x=y", null), (request.Query("code"), request.Query("state"), request.Query("error")));
        await request.AnswerAsync(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes("Zurück zu Axiom"));

        using HttpResponseMessage answer = await back;
        Assert.Equal("Zurück zu Axiom", await answer.Content.ReadAsStringAsync(Token));
        Assert.Equal("text/html", answer.Content.Headers.ContentType!.MediaType);
    }

    [Theory]
    [InlineData("GET http://example.com/ HTTP/1.1\r\n\r\n")] // As to a proxy.
    [InlineData("GET @example.com/ HTTP/1.1\r\n\r\n")]
    [InlineData("nonsense\r\n\r\n")]
    [InlineData("GET / HTTP/1.1")]
    public async Task AnythingElseIsHungUpOn(string sent)
    {
        using var server = new LoopbackServer();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, Token);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sent), Token);
        client.Client.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await stream.ReadAsync(new byte[10], Token));
    }

    [Fact]
    public async Task ThePortCanBeUsedAgainAtOnceButNotTwice()
    {
        int port;
        using (var first = new LoopbackServer())
        {
            port = first.Port;
            Assert.Throws<SocketException>(() => new LoopbackServer(port));
        }
        for (int round = 0; round < 3; round++) // Todoist only returns to one fixed port.
        {
            using var server = new LoopbackServer(port);
            using var web = new HttpClient();
            Task<string> page = web.GetStringAsync($"http://127.0.0.1:{port}/", Token);
            await (await server.NextAsync(Token))!.AnswerAsync(200, body: "ok"u8.ToArray());
            Assert.Equal("ok", await page);
        }
    }

    [Fact]
    public async Task ClosingItEndsTheWait()
    {
        var server = new LoopbackServer();
        Task<LoopbackRequest?> next = server.NextAsync(Token);
        server.Dispose();
        Assert.Null(await next);
    }
}
