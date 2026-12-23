namespace Axiom.Core.ComputerUse;

/// <summary>The shared prompts speak of Windows. These are the sentences that differ on Linux and macOS.</summary>
internal static class PlatformPrompt
{
    public static IReadOnlyList<(string Windows, string Here)> Replacements(bool mac) =>
    [
        ("You operate a real Windows desktop", mac ? "You operate a real macOS desktop" : "You operate a real Linux desktop"),
        ("(example: Microsoft Edge, File Explorer, Notepad). Never click taskbar icons.",
            mac ? "(example: Safari, Finder, TextEdit). Never click Dock icons." : "(example: Firefox, Files, Text Editor). Never click taskbar or dock icons."),
        ("- Allowed launch keys: Win+S (Search), Win+E (Explorer), Win+I (Settings), Win+D (Desktop). Win+R and Win+X are blocked.",
            "- Open apps only with type=open. " + (mac ? "Keys that quit apps or open Spotlight" : "The Super key and keys that open launchers")
            + " are blocked, and terminals, password prompts and permission dialogs cannot be operated."),
        ("key uses combos like Enter, Tab, Ctrl+S, Win+E, Alt+Tab.",
            "key uses combos like Enter, Tab, Ctrl+S, Alt+Tab." + (mac ? " On this Mac, Ctrl in a combo presses Command." : "")),
        ("\"text\":\"Microsoft Edge\"}}. Do not click the taskbar.", mac ? "\"text\":\"Safari\"}}. Do not click the Dock." : "\"text\":\"Firefox\"}}. Do not click the taskbar."),
        (" through Search; foreground verification is pending.", "; foreground verification is pending."),
    ];

    /// <summary>For <see cref="IDesktop.PressesByName"/>.</summary>
    public static readonly (string Windows, string Here) ByName = (
        "click a named control by sending its target_id WITHOUT x,y; it is the exact control centre and is more reliable than estimating coordinates. Otherwise send x,y and leave target_id empty.",
        "click a named control by sending its target_id WITHOUT x,y. This desktop does not tell where windows are, so that is the ONLY way to click: x,y, drags, double clicks, right clicks and scrolling are refused. Use the keyboard (Tab, arrows, Enter, Page Down, shortcuts) for everything that is not listed.");

    /// <summary>The same where points in the window in front work too.</summary>
    public const string ByNameOrPoint =
        "click a named control by sending its target_id WITHOUT x,y; that is the most reliable way. For everything else send x,y and leave target_id empty: clicks, double clicks, right clicks, drags and scrolling work only inside the window in front. Use type=open or Alt+Tab to bring another program to the front.";

    public static string Adapt(string prompt, bool mac, bool byName = false, bool points = false)
    {
        if (byName)
            prompt = prompt.Replace(ByName.Windows, points ? ByNameOrPoint : ByName.Here, StringComparison.Ordinal).Replace("\" center=(0,0)", "\"", StringComparison.Ordinal);
        foreach ((string windows, string here) in Replacements(mac))
            prompt = prompt.Replace(windows, here, StringComparison.Ordinal);
        return prompt;
    }
}
