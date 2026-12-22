using System.Text.RegularExpressions;

namespace Axiom.Core.ComputerUse;

/// <summary>Input was refused. The message goes to the model as the reason the action was not sent.</summary>
public sealed class ComputerUseRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// What Computer Use never touches on Linux and macOS, checked where input leaves Axiom, whatever the model says:
/// terminals, command launchers, password prompts and stores, permission dialogs and Axiom itself. Every check fails
/// closed: a window that cannot be identified is refused.
/// </summary>
public static class DesktopGuard
{
    private static readonly HashSet<string> Terminals = new(StringComparer.Ordinal)
    {
        "st", "foot", "footclient", "kitty", "alacritty", "tilix", "terminator", "guake", "yakuake", "tilda", "hyper", "tabby", "warp",
        "kgx", "console", "ptyxis", "ghostty", "rio", "contour", "blackbox", "sakura", "roxterm", "termite", "cool-retro-term",
        "iterm", "iterm2", "tmux", "screen", "sh", "bash", "zsh", "fish", "dash", "ksh", "csh", "tcsh", "nu", "pwsh", "powershell",
        "emacs", "gvim", "wezterm", "wezterm-gui", "zutty", "terminology",
    };

    // Programs that run whatever is typed into them as a command.
    private static readonly HashSet<string> Launchers = new(StringComparer.Ordinal)
    {
        "krunner", "rofi", "dmenu", "wofi", "gmrun", "xfrun4", "xfce4-appfinder", "albert", "ulauncher", "synapse", "lxqt-runner",
        "kupfer", "spotlight", "raycast", "alfred", "script editor", "scripteditor", "scripteditor2", "automator", "shortcuts",
    };

    private static readonly HashSet<string> Secrets = new(StringComparer.Ordinal)
    {
        "gcr-prompter", "gcr4-prompter", "seahorse", "kdesu", "kdesudo", "gksu", "gksudo", "1password", "bitwarden", "enpass",
        "securityagent", "loginwindow", "keychain access", "keychainaccess", "passwords", "coreauthd", "coreautha", "authorizationhost",
        "universalaccessauthwarn", "usernotificationcenter", "i3lock", "xsecurelock", "light-locker", "swaylock",
    };

    private static readonly string[] SecretParts = ["pinentry", "polkit", "policykit", "authentication-agent", "askpass", "xdg-desktop-portal", "impl.portal", "kwallet", "gnome-keyring", "keepass", "screensaver", "keyring"];

    private static readonly Regex PromptTitle = new(
        @"^\s*(authentication required|authenticate\b|authorization required|password required|enter (your |the )?(password|passphrase)|unlock (keyring|login keyring|private key|database)|privacy\s*&\s*security|users\s*&\s*groups)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Editors with a terminal of their own: typing is allowed only where the focus is known not to be it.
    private static readonly HashSet<string> EditorsWithTerminals = new(StringComparer.Ordinal)
    {
        "code", "code-oss", "code-insiders", "visual studio code", "codium", "vscodium", "cursor", "windsurf", "electron", "zed", "zed-editor",
        "idea", "pycharm", "webstorm", "rider", "clion", "goland", "phpstorm", "rubymine", "datagrip", "android-studio", "studio",
        "kate", "kdevelop", "qtcreator", "geany", "netbeans", "eclipse", "nova", "xcode",
    };

    // The desktop itself: its search box starts programs, and in some runs commands. Clicks are fine.
    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal)
    {
        "gnome-shell", "plasmashell", "cinnamon", "budgie-panel", "xfce4-panel", "xfce4-popup-whiskermenu", "wrapper-2.0", "mate-panel", "lxqt-panel", "dock",
    };

    private static IEnumerable<string> Names(DesktopWindow window)
    {
        foreach (string raw in window.Names.Append(window.App))
        {
            string name = raw.Trim().ToLowerInvariant();
            if (name.Length == 0)
                continue;
            yield return name;
            // Reverse-domain names: org.gnome.Console, com.apple.Terminal.
            int dot = name.LastIndexOf('.');
            if (dot >= 0 && dot < name.Length - 1)
                yield return name[(dot + 1)..];
        }
    }

    private static bool IsTerminal(string name)
        => Terminals.Contains(name) || name.Contains("terminal", StringComparison.Ordinal) || name.Contains("konsole", StringComparison.Ordinal)
            || name.Contains("xterm", StringComparison.Ordinal) || name.Contains("rxvt", StringComparison.Ordinal)
            || name.EndsWith("term", StringComparison.Ordinal); // mlterm, aterm, cosmic-term and more

    private static bool IsSecret(string name) => Secrets.Contains(name) || SecretParts.Any(part => name.Contains(part, StringComparison.Ordinal));

    /// <summary>
    /// Why no other window may be read or used while this one is in front: nothing tells what is there, or it is a
    /// password prompt, a permission dialog, the lock screen or the desktop's own. Axiom's own window is fine.
    /// </summary>
    public static string? InFront(DesktopWindow? front)
    {
        if (front == null)
            return "What is in front could not be told, so the browser was left alone.";
        if (front.ProcessId == Environment.ProcessId)
            return null;
        List<string> names = Names(front).ToList();
        if (names.Count == 0)
            return "The program in front could not be identified, so the browser was left alone.";
        return names.Any(IsSecret) || names.Any(Shells.Contains) || PromptTitle.IsMatch(front.Title)
            ? "A system window, password prompt or the desktop's own menu is in front. The user must deal with it first."
            : null;
    }

    private static readonly Regex SignInTitle = new(@"^\s*(sign[\s-]?in|log[\s-]?in)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>A browser window whose page calls itself a sign-in page. A page with a password field is one too.</summary>
    public static bool IsSignInTitle(string title) => SignInTitle.IsMatch(title);

    /// <summary>Why this window gets no input, or null.</summary>
    public static string? Window(DesktopWindow? window)
    {
        if (window == null)
            return "No window could be identified there, so nothing was sent.";
        if (window.ProcessId == Environment.ProcessId || Names(window).Contains("axiom"))
            return "Computer Use never operates Axiom's own windows.";
        List<string> names = Names(window).ToList();
        if (names.Count == 0)
            return "The program that owns this window could not be identified, so nothing was sent.";
        if (names.Any(IsTerminal))
            return "Computer Use never operates a terminal. Use the Workplace agent for commands.";
        if (names.Any(Launchers.Contains))
            return "Computer Use never types into a command launcher or script editor. Use type=open with the app's name.";
        if (names.Any(IsSecret) || PromptTitle.IsMatch(window.Title))
            return "Computer Use never touches password prompts, password stores or permission dialogs. The user must handle this window.";
        return null;
    }

    /// <summary>Why nothing may be typed into this window now, or null.</summary>
    public static string? Typing(DesktopWindow? window, FocusKind focus, bool onlyMovesFocus = false)
    {
        if (Window(window) is { } refused)
            return refused;
        if (Names(window!).Any(Shells.Contains) && !onlyMovesFocus)
            return "The desktop's own menu or search has the keyboard, and it runs what is typed. Use type=open with the app's name.";
        if (focus == FocusKind.Password && !onlyMovesFocus)
            return "A password field has the keyboard. Computer Use never types passwords; the user must do that.";
        if (focus == FocusKind.Terminal)
            return "A terminal inside this program has the keyboard. Computer Use never operates a terminal.";
        if (focus == FocusKind.Unknown && Names(window!).Any(EditorsWithTerminals.Contains))
            return "This editor has a built-in terminal and does not say where the keyboard is, so nothing was typed.";
        return null;
    }

    /// <summary>Why this program may not be opened, or null.</summary>
    public static string? Open(InstalledApp app)
    {
        if (app.Terminal)
            return $"{app.Name} runs in a terminal, which Computer Use never opens.";
        var window = new DesktopWindow(0, "", "", 0, default)
        {
            Names = [app.Name, .. app.OtherNames, .. app.Command.Take(1).Select(Path.GetFileName).OfType<string>()],
        };
        return Window(window) is { } refused ? $"{app.Name} was not opened. {refused}" : null;
    }

    /// <summary>
    /// Why this key combination may not be sent, or null. Keys that open launchers, run dialogs or other consoles,
    /// or that close, log out or lock. <paramref name="keys"/> are what will really be pressed.
    /// </summary>
    public static string? Combination(IReadOnlyList<string> keys, bool mac)
    {
        bool Has(string key) => keys.Contains(key);
        bool refused = mac
            ? Has(Keys.Meta) && (Has(Keys.Space) || Has("q") || Has(Keys.Alt) && Has(Keys.Escape) || Has(Keys.Ctrl))
              || Has(Keys.Alt) && Has("f4") || Has(Keys.Ctrl) && Has("f2")
            : Has(Keys.Meta)
              || Has(Keys.Alt) && (Has("f1") || Has("f2") || Has("f4"))
              || Has(Keys.Ctrl) && Has(Keys.Alt)
              || Has(Keys.Ctrl) && Has(Keys.Shift) && Has(Keys.Escape);
        return refused
            ? $"The keys {string.Join("+", keys)} open launchers or close and control the system, so they are never sent. Use type=open to open an app."
            : null;
    }
}
