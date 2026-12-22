namespace Axiom.Core.ComputerUse;

/// <summary>
/// Finds the program meant by a name, including the Windows names the planner knows ("Notepad", "File Explorer"), and
/// names a running program by those words too, so that its launch can be verified.
/// </summary>
public static class AppCatalog
{
    private static readonly (string[] Words, string[] Programs)[] Equivalents =
    [
        (["notepad", "text editor"], ["gnome-text-editor", "gedit", "kate", "mousepad", "xed", "pluma", "featherpad", "leafpad", "l3afpad", "textedit"]),
        (["file explorer", "explorer", "file manager"], ["nautilus", "dolphin", "nemo", "thunar", "caja", "pcmanfm", "pcmanfm-qt", "finder"]),
        (["calculator"], ["gnome-calculator", "kcalc", "galculator", "mate-calc", "qalculate-gtk", "calculator"]),
        (["paint", "mspaint"], ["kolourpaint", "pinta", "drawing", "mtpaint"]),
        (["settings", "system settings"], ["gnome-control-center", "systemsettings", "xfce4-settings-manager", "cinnamon-settings", "lxqt-config", "system settings"]),
        (["microsoft edge", "edge"], ["microsoft-edge", "microsoft-edge-stable", "msedge"]),
        (["google chrome", "chrome"], ["google-chrome", "google-chrome-stable", "chrome", "chromium", "chromium-browser"]),
        (["firefox"], ["firefox", "firefox-esr", "firefox-bin"]),
    ];

    /// <summary>The program's name, followed by what else it is called: "gedit (Notepad, text editor)".</summary>
    public static string Display(string program)
    {
        string key = program.Trim().ToLowerInvariant();
        string[] words = Equivalents.Where(entry => entry.Programs.Contains(key)).SelectMany(entry => entry.Words)
            .Where(word => !string.Equals(word, key, StringComparison.Ordinal)).ToArray();
        return words.Length == 0 ? program : $"{program} ({string.Join(", ", words)})";
    }

    public static InstalledApp? Find(string requested, IReadOnlyList<InstalledApp> apps)
    {
        string want = Normalize(requested);
        if (want.Length == 0)
            return null;

        static IEnumerable<string> Keys(InstalledApp app)
            => app.OtherNames.Prepend(app.Name).Concat(app.Command.Take(1).Select(Path.GetFileName).OfType<string>()).Select(Normalize).Where(name => name.Length > 0);

        InstalledApp? exact = apps.FirstOrDefault(app => Normalize(app.Name) == want) ?? apps.FirstOrDefault(app => Keys(app).Contains(want));
        if (exact != null)
            return exact;

        foreach ((string[] words, string[] programs) in Equivalents)
        {
            if (!words.Any(word => Normalize(word) == want))
                continue;
            foreach (string program in programs)
            {
                if (apps.FirstOrDefault(app => Keys(app).Contains(Normalize(program))) is { } found)
                    return found;
            }
        }

        // Like the Windows app: the longest words of the request that a program's name contains.
        string[] tokens = requested.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries).Select(Normalize)
            .Where(token => token.Length >= 3 && token is not ("microsoft" or "windows" or "app" or "application" or "the")).ToArray();
        return apps.Select(app => (App: app, Score: tokens.Where(token => Keys(app).Any(key => key.Contains(token, StringComparison.Ordinal))).Sum(token => token.Length)))
            .Where(found => found.Score > 0).OrderByDescending(found => found.Score).ThenBy(found => found.App.Name.Length).Select(found => found.App).FirstOrDefault();
    }

    private static string Normalize(string value) => new string((value ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}
