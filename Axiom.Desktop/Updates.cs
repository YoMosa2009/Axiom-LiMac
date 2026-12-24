using System.Reflection;
using Axiom.Core.Updates;

namespace Axiom.Desktop;

/// <summary>Sets up updates for this copy from what the build wrote into it.</summary>
internal static class Updates
{
    public static bool IsTestCopy => Built("AxiomTestBuild") == "true";

    private static string Built(string name) =>
        typeof(Updates).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(data => data.Key == name).Value ?? string.Empty;

    public static UpdateController Create(Func<Task> closeApp)
    {
        bool testBuild = IsTestCopy;
        string feed = testBuild ? PortRelease.TestFeed : PortRelease.PublicFeed;
        string? finalFeed = testBuild ? PortRelease.PublicFeed : null;
#if DEV_SCRIPT
        if (Environment.GetEnvironmentVariable("AXIOM_UPDATE_FEED") is { } testFeed)
            (feed, finalFeed) = (testFeed, Environment.GetEnvironmentVariable("AXIOM_FINAL_FEED"));
#endif
        return new(PortInstall.Find(AppContext.BaseDirectory, Built("AxiomRuntime"), typeof(Updates).Assembly.GetName().Version!), feed, testBuild, closeApp, finalFeed);
    }
}
