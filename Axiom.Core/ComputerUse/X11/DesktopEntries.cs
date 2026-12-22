using System.Diagnostics;
using System.Text;

namespace Axiom.Core.ComputerUse.X11;

/// <summary>The installed programs as the desktop's menu lists them (.desktop files), started without a shell.</summary>
internal static class DesktopEntries
{
    public static IReadOnlyList<string> Folders()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } own ? own : Path.Combine(home, ".local", "share");
        string shared = Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } dirs ? dirs : "/usr/local/share:/usr/share";
        return new[] { data }.Concat(shared.Split(':', StringSplitOptions.RemoveEmptyEntries))
            .Concat([Path.Combine(data, "flatpak", "exports", "share"), "/var/lib/flatpak/exports/share", "/var/lib/snapd/desktop"])
            .Where(Path.IsPathRooted).Select(folder => Path.Combine(folder, "applications")).Distinct().ToList();
    }

    public static IReadOnlyList<InstalledApp> Read(IReadOnlyList<string> folders)
    {
        var apps = new Dictionary<string, InstalledApp>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string folder in folders)
        {
            string[] files;
            try { files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.desktop") : []; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string file in files)
            {
                // The first folder that has a file decides, also when it hides the program.
                if (!seen.Add(Path.GetFileName(file)))
                    continue;
                if (Parse(file) is { } app)
                    apps[file] = app;
            }
        }
        return apps.Values.ToList();
    }

    public static InstalledApp? Parse(string file)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            bool inEntry = false;
            foreach (string line in File.ReadLines(file))
            {
                if (line.StartsWith('['))
                    inEntry = line.Trim() == "[Desktop Entry]";
                else if (inEntry && line.IndexOf('=') is > 0 and var at)
                    values.TryAdd(line[..at].Trim(), line[(at + 1)..].Trim());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string Get(string key) => values.GetValueOrDefault(key, "");
        if (Get("Type") != "Application" || Get("Hidden") == "true" || Get("NoDisplay") == "true" || Get("Name").Length == 0)
            return null;
        List<string> command = SplitExec(Get("Exec"));
        if (command.Count == 0)
            return null;
        string[] categories = Get("Categories").Split(';', StringSplitOptions.RemoveEmptyEntries);
        return new InstalledApp(Get("Name"), file, command)
        {
            OtherNames = new[] { Get("GenericName"), Get("StartupWMClass"), Path.GetFileNameWithoutExtension(file).Split('.')[^1] }.Where(name => name.Length > 0).ToList(),
            Terminal = Get("Terminal") == "true" || categories.Contains("TerminalEmulator") || RunsAShell(command),
        };
    }

    // A menu entry that hands its work to a shell could run anything, so it counts as a terminal.
    private static bool RunsAShell(IReadOnlyList<string> command)
    {
        foreach (string part in command)
        {
            string name = Path.GetFileName(part);
            if (name == "env" || part.Contains('=') || part.StartsWith('-'))
                continue;
            return name is "sh" or "bash" or "zsh" or "fish" or "dash" or "ksh" or "pkexec" or "sudo" or "su" or "doas";
        }
        return true;
    }

    /// <summary>The Exec line of the Desktop Entry specification: quotes and backslashes, field codes removed.</summary>
    public static List<string> SplitExec(string exec)
    {
        var parts = new List<string>();
        var part = new StringBuilder();
        bool quoted = false, any = false;
        for (int i = 0; i < exec.Length; i++)
        {
            char c = exec[i];
            if (c == '"')
                (quoted, any) = (!quoted, true);
            else if (c == '\\' && quoted && i + 1 < exec.Length)
                part.Append(exec[++i]);
            else if (char.IsWhiteSpace(c) && !quoted)
                Finish();
            else if (c == '%' && i + 1 < exec.Length)
            {
                if (exec[++i] == '%')
                    part.Append('%');
            }
            else
                part.Append(c);
        }
        Finish();
        return parts;

        void Finish()
        {
            if (part.Length > 0 || any)
                parts.Add(part.ToString());
            part.Clear();
            any = false;
        }
    }

    public static bool Launch(InstalledApp app)
    {
        var start = new ProcessStartInfo(app.Command[0]) { UseShellExecute = false };
        foreach (string argument in app.Command.Skip(1))
            start.ArgumentList.Add(argument);
        try
        {
            using Process? process = Process.Start(start);
            return process != null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }
}
