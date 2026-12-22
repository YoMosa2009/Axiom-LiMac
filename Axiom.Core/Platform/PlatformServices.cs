namespace Axiom.Core.Platform;

/// <summary>Everything Axiom needs from the operating system beyond files and the UI toolkit.</summary>
public sealed record PlatformServices(
    string Name,
    ISecretStore Secrets,
    IAgentShell AgentShell,
    IBrowserLocator Browsers,
    ISpeechOutput Speech,
    INotifier Notifier,
    IScreenAndInput ScreenAndInput,
    ILinkOpener Links)
{
    public static PlatformServices CreateForThisSystem()
    {
        IAgentShell shell = new DisabledAgentShell();
        IScreenAndInput screen = new NoScreenAndInputYet();
        if (OperatingSystem.IsMacOS())
            return new("macOS", new MacKeychainSecretStore(), shell, new UnixBrowserLocator(UnixBrowserLocator.MacPaths),
                new CommandSpeechOutput("say"), new MacNotifier(), screen, new CommandLinkOpener("open"));
        if (OperatingSystem.IsLinux())
            return new("Linux", new LinuxSecretServiceStore(), shell, new UnixBrowserLocator(UnixBrowserLocator.LinuxPaths),
                new CommandSpeechOutput("spd-say", "espeak-ng", "espeak"), new LinuxNotifier(), screen, new CommandLinkOpener("xdg-open"));
        // Windows runs this app only for development; the WPF app is the Windows edition.
        return new("Windows (development)", new MemorySecretStore("This build is for Linux and macOS."), shell, new UnixBrowserLocator([]),
            new CommandSpeechOutput(), new NoNotifier(), screen, new CommandLinkOpener());
    }
}

/// <summary>
/// Keeps API keys in the system's own key store. A store that is not available keeps them in memory for this run only
/// and says so: keys are never written to a file.
/// </summary>
public interface ISecretStore
{
    /// <summary>True when secrets survive a restart, protected by the system.</summary>
    bool IsPersistent { get; }

    /// <summary>One sentence for the user, e.g. where the key is kept or why it is not kept.</summary>
    string Status { get; }

    /// <summary>Stores a secret; an empty value removes it. Returns false when it could only be kept in memory.</summary>
    bool Save(string name, string value);

    string? Load(string name);
}

/// <summary>Runs the coding agent's shell commands.</summary>
public interface IAgentShell
{
    bool IsEnabled { get; }
    string DisabledReason { get; }
}

public interface IBrowserLocator
{
    IReadOnlyList<InstalledBrowser> Find();
}

public sealed record InstalledBrowser(string Id, string Name, string ExecutablePath, bool IsChromium);

public interface ISpeechOutput
{
    bool IsAvailable { get; }
    Task SpeakAsync(string text, CancellationToken token = default);
}

public interface INotifier
{
    bool IsAvailable { get; }
    bool Notify(string title, string body);
}

/// <summary>Screen capture and mouse/keyboard control for @ComputerUse.</summary>
public interface IScreenAndInput
{
    bool IsAvailable { get; }
    string Status { get; }
}

public interface ILinkOpener
{
    /// <summary>Opens a web or mail link in the user's default app. Every other scheme is refused.</summary>
    bool Open(string url);

    /// <summary>Shows a folder that exists in the user's file manager.</summary>
    bool OpenFolder(string path);
}

internal sealed class DisabledAgentShell : IAgentShell
{
    public bool IsEnabled => false;
    // CommandSafetyReviewer.ReferencesPathOutsideScope knows only Windows paths, so on these systems it would let a
    // command leave the project folder unnoticed. AgentToolExecutor also refuses on its own.
    public string DisabledReason => "Agent commands are off on this system until the project-folder check understands its paths.";
}

internal sealed class NoScreenAndInputYet : IScreenAndInput
{
    public bool IsAvailable => false;
    public string Status => "@ComputerUse is not ready on this system yet.";
}

internal sealed class NoNotifier : INotifier
{
    public bool IsAvailable => false;
    public bool Notify(string title, string body) => false;
}
