namespace Axiom.Core.ComputerUse;

/// <summary>The key names of a combination such as "Ctrl+T", read as the Windows app reads them.</summary>
public static class Keys
{
    public const string Ctrl = "ctrl", Alt = "alt", Shift = "shift", Meta = "meta", Enter = "enter", Escape = "escape", Tab = "tab", Space = "space";

    /// <summary>Unknown names are left out, as on Windows.</summary>
    public static List<string> Parse(string? combo)
    {
        var result = new List<string>();
        foreach (string part in (combo ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Map(part.ToLowerInvariant()) is { } key && !result.Contains(key))
                result.Add(key);
        }
        return result;
    }

    private static string? Map(string name) => name switch
    {
        "ctrl" or "control" => Ctrl,
        "alt" or "option" => Alt,
        "shift" => Shift,
        "win" or "meta" or "cmd" or "super" => Meta,
        "enter" or "return" => Enter,
        "esc" or "escape" => Escape,
        "tab" => Tab,
        "space" or "spacebar" => Space,
        "backspace" or "bksp" => "backspace",
        "delete" or "del" => "delete",
        "pgup" => "pageup",
        "pgdn" => "pagedown",
        "home" or "end" or "pageup" or "pagedown" or "up" or "down" or "left" or "right" => name,
        "f1" or "f2" or "f3" or "f4" or "f5" or "f6" or "f7" or "f8" or "f9" or "f10" or "f11" or "f12" => name,
        _ => name.Length == 1 && (char.IsAsciiLetter(name[0]) || char.IsAsciiDigit(name[0])) ? name : null,
    };

    /// <summary>macOS uses Command where the others use Ctrl, and the model and the controller speak of Ctrl.</summary>
    public static List<string> ForMac(IReadOnlyList<string> keys)
        => keys.Select(key => key == Ctrl ? Meta : key).Distinct().ToList();
}
