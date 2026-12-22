using System.Diagnostics;

namespace Axiom.Core.Platform;

/// <summary>Whether this desktop shows tray icons at all. GNOME without an extension, for example, does not.</summary>
internal static class TrayHost
{
    public static bool IsThere()
    {
        if (!OperatingSystem.IsLinux())
            return true;
        if (SystemTool.Find("dbus-send") is not { } tool)
            return false;
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[]
        {
            "--session", "--print-reply", "--reply-timeout=2000", "--dest=org.kde.StatusNotifierWatcher", "/StatusNotifierWatcher",
            "org.freedesktop.DBus.Properties.Get", "string:org.kde.StatusNotifierWatcher", "string:IsStatusNotifierHostRegistered"
        })
            start.ArgumentList.Add(argument);
        try
        {
            using Process process = Process.Start(start)!;
            Task<string> answer = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (process.WaitForExit(4000))
                return process.ExitCode == 0 && answer.GetAwaiter().GetResult().Contains("boolean true", StringComparison.Ordinal);
            process.Kill();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
        }
        return false;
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
