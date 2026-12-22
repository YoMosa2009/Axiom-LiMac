using System.Diagnostics;
using Malx_AI;

namespace Axiom.Core.Platform;

/// <summary>Finds and starts fixed system tools. Arguments are passed as a list, so no shell ever parses them.</summary>
internal static class SystemTool
{
    public static string? Find(params string[] names)
    {
        string[] folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return names
            .SelectMany(name => folders.Where(Path.IsPathRooted).Select(folder => Path.Combine(folder, name)))
            .FirstOrDefault(File.Exists);
    }

    public static Process? Start(string path, params string[] arguments)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            Process? process = Process.Start(start);
            // Read both streams so a chatty tool cannot block on a full pipe.
            process?.BeginOutputReadLine();
            process?.BeginErrorReadLine();
            process?.StandardInput.Close();
            return process;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}

internal sealed class CommandLinkOpener(params string[] tools) : ILinkOpener
{
    private readonly string? _tool = SystemTool.Find(tools);

    public static bool IsAllowed(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto);

    public bool Open(string url) => IsAllowed(url) && Start(new Uri(url).AbsoluteUri);

    // A full path always starts with "/" (or a drive), so the tool cannot read it as a switch.
    public bool OpenFolder(string path) => Directory.Exists(path) && Start(Path.GetFullPath(path));

    private bool Start(string target)
    {
        if (_tool == null)
            return false;
        using Process? process = SystemTool.Start(_tool, target);
        return process != null;
    }
}

internal sealed class CommandSpeechOutput(params string[] tools) : ISpeechOutput
{
    private readonly string? _tool = SystemTool.Find(tools);

    public bool IsAvailable => _tool != null;

    public async Task SpeakAsync(string text, CancellationToken token = default)
    {
        if (_tool == null || string.IsNullOrWhiteSpace(text))
            return;
        // "--" ends the options, so text that starts with "-" is spoken, not read as a switch.
        string[] arguments = Path.GetFileName(_tool) == "spd-say" ? ["--wait", "--", text] : ["--", text];
        using Process? process = SystemTool.Start(_tool, arguments);
        if (process == null)
            return;
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { ProcessTree.Kill(process); } catch (InvalidOperationException) { }
            // The speech service goes on with what it was given until it is told to stop.
            if (Path.GetFileName(_tool) == "spd-say")
                using (SystemTool.Start(_tool, "-C")) { }
            throw;
        }
    }
}

internal sealed class LinuxNotifier : INotifier
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(10);
    private readonly string? _tool = SystemTool.Find("notify-send");
    private bool? _reportsClicks;
    public bool IsAvailable => _tool != null;

    public bool Notify(string title, string body, Action? opened = null)
    {
        if (_tool == null)
            return false;
        if (opened == null || !(_reportsClicks ??= Help().Contains("--action", StringComparison.Ordinal)))
        {
            using Process? process = SystemTool.Start(_tool, "--app-name=Axiom", "--", title, body);
            return process != null;
        }
        // With an action it stays until the message is gone, and prints the action's name on a click.
        var start = new ProcessStartInfo(_tool) { RedirectStandardOutput = true };
        foreach (string argument in new[] { "--app-name=Axiom", "--action=default=Open", "--", title, body })
            start.ArgumentList.Add(argument);
        try
        {
            Process waiting = Process.Start(start)!;
            _ = WaitForClickAsync(waiting, opened);
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task WaitForClickAsync(Process process, Action opened)
    {
        using (process)
        {
            try
            {
                string answer = await process.StandardOutput.ReadToEndAsync().WaitAsync(LongestWait).ConfigureAwait(false);
                if (answer.Trim() == "default")
                    opened();
            }
            catch (TimeoutException)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
            }
        }
    }

    private string Help()
    {
        try
        {
            using Process process = Process.Start(new ProcessStartInfo(_tool!, "--help") { RedirectStandardOutput = true })!;
            string text = process.StandardOutput.ReadToEnd();
            process.WaitForExit(2000);
            return text;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }
}

internal sealed class MacNotifier : INotifier
{
    private readonly string? _tool = SystemTool.Find("osascript");
    public bool IsAvailable => _tool != null;

    // A click on it opens the Script Editor, not Axiom: macOS counts osascript as the sender.
    public bool Notify(string title, string body, Action? opened = null)
    {
        if (_tool == null)
            return false;
        // The texts travel as arguments, never inside the script.
        using Process? process = SystemTool.Start(_tool,
            "-e", "on run argv", "-e", "display notification (item 2 of argv) with title (item 1 of argv)", "-e", "end run", "--", title, body);
        return process != null;
    }
}

internal sealed class UnixBrowserLocator(IReadOnlyList<(string Id, string Name, bool Chromium, string[] Paths)> known) : IBrowserLocator
{
    public static readonly (string Id, string Name, bool Chromium, string[] Paths)[] LinuxPaths =
    [
        ("chrome", "Google Chrome", true, ["/usr/bin/google-chrome-stable", "/usr/bin/google-chrome", "/opt/google/chrome/chrome"]),
        ("chromium", "Chromium", true, ["/usr/bin/chromium", "/usr/bin/chromium-browser", "/snap/bin/chromium"]),
        ("edge", "Microsoft Edge", true, ["/usr/bin/microsoft-edge-stable", "/usr/bin/microsoft-edge", "/opt/microsoft/msedge/msedge"]),
        ("brave", "Brave", true, ["/usr/bin/brave-browser", "/usr/bin/brave", "/snap/bin/brave"]),
        ("firefox", "Mozilla Firefox", false, ["/usr/bin/firefox", "/usr/bin/firefox-esr", "/snap/bin/firefox"]),
        ("opera", "Opera", true, ["/usr/bin/opera"]),
    ];

    public static readonly (string Id, string Name, bool Chromium, string[] Paths)[] MacPaths =
    [
        ("chrome", "Google Chrome", true, ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"]),
        ("chromium", "Chromium", true, ["/Applications/Chromium.app/Contents/MacOS/Chromium"]),
        ("edge", "Microsoft Edge", true, ["/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"]),
        ("brave", "Brave", true, ["/Applications/Brave Browser.app/Contents/MacOS/Brave Browser"]),
        ("firefox", "Mozilla Firefox", false, ["/Applications/Firefox.app/Contents/MacOS/firefox"]),
        ("opera", "Opera", true, ["/Applications/Opera.app/Contents/MacOS/Opera"]),
        ("safari", "Safari", false, ["/Applications/Safari.app/Contents/MacOS/Safari"]),
    ];

    public IReadOnlyList<InstalledBrowser> Find() => known
        .Select(browser => (browser, path: browser.Paths.FirstOrDefault(File.Exists)))
        .Where(found => found.path != null)
        .Select(found => new InstalledBrowser(found.browser.Id, found.browser.Name, found.path!, found.browser.Chromium))
        .ToList();
}
