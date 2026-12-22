using System.Security.Cryptography;
using System.Text;
using Malx_AI;
using Malx_AI.Agent;

namespace Axiom.Core.Platform.Sandbox;

/// <summary>What a command in a folder scope may touch. Everything not listed here or by the system rules is refused.</summary>
/// <param name="Write">The project (first), the run's temporary folder and the sandbox's own cache.</param>
/// <param name="Read">Tool folders in the home folder, and what the user attached.</param>
internal sealed record SandboxPolicy(IReadOnlyList<string> Write, IReadOnlyList<string> Read, string Home, string Data)
{
    // Read only, never written: each holds programs, packages or settings that later run outside the sandbox.
    // Left out on purpose: saved sign-ins (.git-credentials, .config/git/credentials, .config/gh, .netrc, .npmrc,
    // .docker/config.json, .cargo/credentials, NuGet.Config, settings.xml, gradle.properties, .dotnet/corefx
    // certificates) and ~/.cache and ~/Library/Caches (browser data).
    private static readonly string[] ToolFolders =
    [
        ".gitconfig", ".config/git/config", ".config/git/ignore", ".config/git/attributes", ".nuget/packages", ".npm/_cacache", ".cargo/bin", ".cargo/registry", ".cargo/git", ".rustup",
        ".dotnet/dotnet", ".dotnet/host", ".dotnet/shared", ".dotnet/sdk", ".dotnet/sdk-manifests", ".dotnet/packs",
        ".dotnet/templates", ".dotnet/metadata", ".dotnet/tools", "go/bin", "go/pkg/mod", ".gradle/caches", ".gradle/wrapper",
        ".m2/repository", ".local/bin", ".local/lib", ".nvm/versions", ".pyenv/shims", ".pyenv/versions", ".volta", ".bun/bin", ".deno/bin",
    ];

    private static readonly string[] Secrets = [".ssh", ".gnupg", ".aws"];

    public static SandboxPolicy Create(AgentScope scope, string home, string data, string temp)
    {
        if (string.IsNullOrWhiteSpace(scope.RootPath) || !Directory.Exists(scope.RootPath))
            throw new InvalidOperationException("The command did not run: the project folder does not exist.");
        string literal = Path.GetFullPath(scope.RootPath).TrimEnd('/');
        string root = AgentScope.RealPath(scope.RootPath);
        home = AgentScope.RealPath(home);
        data = AgentScope.RealPath(data);
        RefuseBroadRoot(root, home, data);

        // Package and build caches of our own, one set per project: nothing a command writes there is used outside.
        string cache = Path.Combine(home, OperatingSystem.IsMacOS() ? "Library/Caches" : ".cache", "axiom-sandbox",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..16]);
        Directory.CreateDirectory(cache);

        List<string> write = [root, AgentScope.RealPath(temp), AgentScope.RealPath(cache)];
        if (literal.Length > 0 && literal != root)
            write.Add(literal);

        var read = new List<string>();
        foreach (string folder in ToolFolders)
            Add(Path.Combine(home, folder), Secrets.Select(s => Path.Combine(home, s)).Append(data));
        // The user chose these, so they may lie anywhere, but never open the whole home or data folder.
        foreach (string given in scope.ReadableAttachments.Concat(scope.ReadableInternal))
            if (!string.IsNullOrWhiteSpace(given) && !AgentScope.Within(literal, Path.GetFullPath(given)))
                Add(Path.GetFullPath(given), []);
        return new(write, read, home, data);

        void Add(string path, IEnumerable<string> closed)
        {
            if (!Path.Exists(path))
                return;
            string real = AgentScope.RealPath(path);
            if (AgentScope.Within(real, home) || AgentScope.Within(real, data)
                || closed.Any(c => AgentScope.Within(c, real) || AgentScope.Within(real, c)))
                return;
            read.Add(path);
            if (real != path)
                read.Add(real);
        }
    }

    private static void RefuseBroadRoot(string root, string home, string data)
    {
        bool tooBroad = AgentScope.Within(root, home) || AgentScope.Within(root, data) || AgentScope.Within(data, root);
        if (!tooBroad && AgentScope.Within(home, root))
        {
            // Hidden folders in the home folder hold keys, browser profiles and things that start by themselves.
            string first = root[(home.Length + 1)..].Split('/')[0];
            tooBroad = first.StartsWith('.') || OperatingSystem.IsMacOS() && first.Equals("Library", StringComparison.OrdinalIgnoreCase);
        }
        if (tooBroad)
            throw new InvalidOperationException($"The command did not run: '{root}' is too broad or too private to be a project folder "
                + "(the home folder, a hidden folder in it, or Axiom's own data). Choose a narrower folder.");
    }
}
