using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Malx_AI.Mcp
{
    /// <summary>The two ways the connectors leave the app: web requests and the user's browser.</summary>
    internal static class McpHttp
    {
        /// <summary>Set only by tests: every connector request then goes to this local server instead.</summary>
        internal static Uri? TestServer { get; set; }

        /// <summary>Opens a sign-in page. Each app or test may replace it.</summary>
        internal static Action<string> OpenBrowser { get; set; } =
            url => Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

        internal static HttpMessageHandler CreateHandler() => new Redirect();

        private sealed class Redirect : DelegatingHandler
        {
            public Redirect() : base(new HttpClientHandler()) { }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (TestServer is { } server && request.RequestUri is { } uri)
                    request.RequestUri = new Uri(server, "/" + uri.Host + uri.PathAndQuery);
                return base.SendAsync(request, cancellationToken);
            }
        }
    }
}
