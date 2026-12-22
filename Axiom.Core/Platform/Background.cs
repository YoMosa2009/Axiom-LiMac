using System.Diagnostics;

namespace Axiom.Core.Platform;

/// <summary>Whether this desktop shows tray icons at all. GNOME without an extension, for example, does not.</summary>
internal static class TrayHost
{
    public static bool IsThere() =>
        !OperatingSystem.IsLinux() || Ask("IsStatusNotifierHostRegistered")?.Contains("boolean true", StringComparison.Ordinal) == true;

    /// <summary>
    /// Whether this process's own icon is in the tray now. A desktop can show tray icons and still not have this one, and
    /// a window hidden then could not be brought back.
    /// </summary>
    public static bool HasIconOf(int processId) =>
        !OperatingSystem.IsLinux() || Lists(Ask("RegisteredStatusNotifierItems"), processId);

    /// <summary>Whether the tray's list of items names the icon of this process, as Avalonia names it on the bus.</summary>
    internal static bool Lists(string? items, int processId) =>
        items?.Contains(FormattableString.Invariant($"org.kde.StatusNotifierItem-{processId}-"), StringComparison.Ordinal) == true;

    private static string? Ask(string property)
    {
        if (SystemTool.Find("dbus-send") is not { } tool)
            return null;
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[]
        {
            "--session", "--print-reply", "--reply-timeout=2000", "--dest=org.kde.StatusNotifierWatcher", "/StatusNotifierWatcher",
            "org.freedesktop.DBus.Properties.Get", "string:org.kde.StatusNotifierWatcher", "string:" + property
        })
            start.ArgumentList.Add(argument);
        try
        {
            using Process process = Process.Start(start)!;
            Task<string> answer = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (process.WaitForExit(4000))
                return process.ExitCode == 0 ? answer.GetAwaiter().GetResult() : null;
            process.Kill();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
        }
        return null;
    }
}

/// <summary>Starting Axiom a second time brings the running copy forward: the new one leaves a file, the old one sees it.</summary>
internal static class SecondCopy
{
    private const string Name = "show-window";
    private static FileSystemWatcher? _watcher;

    public static void AskToShow(string folder)
    {
        try
        {
            File.WriteAllText(Path.Combine(folder, Name), string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void Watch(string folder, Action show)
    {
        string file = Path.Combine(folder, Name);
        try
        {
            File.Delete(file);
            _watcher?.Dispose();
            _watcher = new FileSystemWatcher(folder, Name) { EnableRaisingEvents = true };
            _watcher.Created += (_, _) =>
            {
                // macOS may report one file twice, or one that was there before: only a file that is really there counts.
                if (!File.Exists(file))
                    return;
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                show();
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No more folder watches on this system: the second copy still says that Axiom runs.
        }
    }
}
