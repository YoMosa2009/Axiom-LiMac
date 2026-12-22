using System.Runtime.CompilerServices;
using Axiom.Core.Platform.Sandbox;
using System.Xml.Linq;

namespace Axiom.Core.Tests;

internal static class TestSetup
{
    public static string DataFolder { get; } = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));

    /// <summary>AppDataPaths reads the folder once, so it must be set before any test touches the app's code.</summary>
    [ModuleInitializer]
    internal static void UseTestDataFolder()
    {
        // The sandbox starts the running program as its helper, which here is the test program.
        if (Environment.GetCommandLineArgs() is [_, SandboxHelper.Argument, ..] line)
            Environment.Exit(SandboxHelper.Run(line[1..]));
        Directory.CreateDirectory(DataFolder);
        Environment.SetEnvironmentVariable("AXIOM_DATA_DIR", DataFolder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(DataFolder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }

    public static string NewFolder()
    {
        string folder = Path.Combine(DataFolder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Null when the tests run away from the repository, e.g. inside the Linux test root.</summary>
    public static string? RepositoryRoot()
    {
        for (DirectoryInfo? folder = new(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "Axiom.Core", "Axiom.Core.csproj")))
                return folder.FullName;
        return null;
    }

    public static HashSet<string> LinkedSources(string project) => XDocument.Load(project).Descendants("Compile")
        .Select(item => item.Attribute("Include")?.Value.Replace('\\', '/'))
        .OfType<string>().Where(path => path.StartsWith("../Malx_AI/", StringComparison.Ordinal)).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
