using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace Axiom.Core.Tests;

/// <summary>
/// Which page each connector of a finished package opens. AXIOM_PACKAGE_DIR names the folder with its Axiom.Core.dll; no
/// browser starts and nobody signs in. Only GitHub is asked for anything: the code that its sign-in page wants typed in.
/// What the package calls itself is printed as a SHA-256, never as it is.
/// </summary>
public sealed class PackagedSignInCheck(ITestOutputHelper output)
{
    private static readonly string? Folder = Environment.GetEnvironmentVariable("AXIOM_PACKAGE_DIR");

    [Theory]
    [InlineData("ConnectGoogleAccountAsync", "")] // Not built in: these want the user's own app ID and say so.
    [InlineData("ConnectTodoistAsync", "")]
    [InlineData("ConnectGitHubAsync", "https://github.com/login/device")]
    public async Task EachSignInOpensItsPage(string connect, string page)
    {
        Assert.SkipWhen(Folder == null, "No package to look at.");
        Assembly core = new Package(Folder!).LoadFromAssemblyPath(Path.Combine(Folder!, "Axiom.Core.dll"));
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string opened = string.Empty;
        core.GetType("Malx_AI.Mcp.McpHttp", true)!.GetProperty("OpenBrowser", Any)!.SetValue(null, (Action<string>)(url =>
        {
            opened = url;
            stop.Cancel();
        }));

        // Without its key store, as nothing gets as far as saving something.
        Type kind = core.GetType("Malx_AI.Mcp.McpConnectorService", true)!;
        object service = RuntimeHelpers.GetUninitializedObject(kind);
        foreach (string name in new[] { "_gate", "_state", "_oauth", "_gitHubOAuth", "_todoistOAuth" })
        {
            FieldInfo field = kind.GetField(name, Any)!;
            field.SetValue(service, Activator.CreateInstance(field.FieldType, nonPublic: true));
        }
        string failure = string.Empty;
        try
        {
            await (Task)kind.GetMethod(connect, Any)!.Invoke(service, [stop.Token, null])!;
        }
        catch (Exception ex)
        {
            failure = $"{ex.GetType().Name}: {ex.Message}";
        }
        if (page.Length == 0)
        {
            Assert.Equal(string.Empty, opened);
            Assert.Matches("not (set up|configured)", failure);
            // The compiler leaves these methods out when the build brings no value for them.
            foreach (string value in new[] { "GoogleClientId", "GoogleClientSecret", "GitHubClientSecret", "TodoistClientId", "TodoistClientSecret" })
                Assert.Null(core.GetType("Malx_AI.Mcp.McpOAuthBuiltIns", true)!.GetMethod("TryGet" + value, Any));
            output.WriteLine(connect + " opens nothing and says that it is not set up; no value for it is in the package");
            return;
        }
        Assert.True(opened.Length > 0, "No page was opened. " + failure);

        var url = new Uri(opened);
        output.WriteLine(connect + " opens " + url.GetLeftPart(UriPartial.Path));
        foreach (string pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = pair.Split('=', 2);
            string value = Uri.UnescapeDataString(parts[1]);
            output.WriteLine($"  {parts[0]} = " + parts[0] switch
            {
                "client_id" => "sha256 " + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value))),
                "state" or "code_challenge" => $"{value.Length} characters",
                _ => value
            });
        }
        Assert.Equal(page, url.GetLeftPart(UriPartial.Path));
    }

    private sealed class Package(string folder) : AssemblyLoadContext("package")
    {
        protected override Assembly? Load(AssemblyName name) =>
            File.Exists(Path.Combine(folder, name.Name + ".dll")) && !name.Name!.StartsWith("System.") ? LoadFromAssemblyPath(Path.Combine(folder, name.Name + ".dll")) : null;
    }
}
