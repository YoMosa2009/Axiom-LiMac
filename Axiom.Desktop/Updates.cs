using System.Reflection;
using Axiom.Core.Updates;

namespace Axiom.Desktop;

/// <summary>Sets up updates for this copy from what the build wrote into it.</summary>
internal static class Updates
{
    public static UpdateController Create(Func<Task> closeApp)
    {
        Assembly app = typeof(Updates).Assembly;
        string Built(string name) => app.GetCustomAttributes<AssemblyMetadataAttribute>().First(data => data.Key == name).Value ?? string.Empty;
        bool testBuild = Built("AxiomTestBuild") == "true";
        string feed = testBuild ? PortRelease.TestFeed : PortRelease.PublicFeed;
#if DEV_SCRIPT
        feed = Environment.GetEnvironmentVariable("AXIOM_UPDATE_FEED") ?? feed;
#endif
        return new(PortInstall.Find(AppContext.BaseDirectory, Built("AxiomRuntime"), app.GetName().Version!), feed, testBuild, closeApp);
    }
}
