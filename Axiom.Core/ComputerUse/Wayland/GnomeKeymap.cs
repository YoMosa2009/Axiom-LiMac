using System.Runtime.InteropServices;
using System.Text;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>
/// What GNOME can type from a keysym. mutter looks each one up on the current keyboard layout and drops what is not
/// there, without an error to the sender (notify_keyval_in_impl, "No keycode found for keyval"). It reaches a key only
/// plain, with Shift or with AltGr, and compares keysym values exactly: a layout's Cyrillic, Greek or euro key has its
/// own keysym, not the Unicode one. So what is sent is chosen from the layout itself.
/// </summary>
internal sealed class GnomeKeymap
{
    private const uint Level3Shift = 0xfe03;
    private const int KeypadFirst = 0xff80, KeypadLast = 0xffbd;

    // One table for each layout of the keymap: keysym to the level mutter would find it at.
    private readonly List<Dictionary<uint, int>> _layouts = [];
    private readonly Func<uint, uint> _unicode;

    /// <param name="at">The keysym at a key, layout and level; 0 where there is none.</param>
    internal GnomeKeymap(int firstKey, int lastKey, Func<int, int, int, uint> at, Func<uint, uint> unicode)
    {
        _unicode = unicode;
        for (int layout = 0; layout < 4; layout++)
        {
            var table = new Dictionary<uint, int>();
            bool own = false;
            for (int key = firstKey; key < lastKey; key++) // mutter leaves the last one out.
            {
                // A key with fewer layouts (Shift, space) is the same key in all of them.
                int from = Enumerable.Range(0, 8).Any(level => at(key, layout, level) != 0) ? layout : 0;
                for (int level = 0; level < 8; level++)
                    if (at(key, from, level) is var keysym && keysym != 0)
                    {
                        own |= from == layout;
                        table.TryAdd(keysym, level);
                    }
            }
            if (!own)
                break;
            _layouts.Add(table);
        }
    }

    /// <summary>
    /// The keysym that types <paramref name="rune"/>, or null. <paramref name="layout"/> is the active one; when that is
    /// not known, the keysym has to work on every layout there is.
    /// </summary>
    internal int? KeysymFor(int rune, int? layout)
    {
        List<Dictionary<uint, int>> wanted = layout is { } one && one >= 0 && one < _layouts.Count ? [_layouts[one]] : _layouts;
        if (wanted.Count == 0)
            return null;
        uint direct = (uint)(rune < 0x100 ? rune : 0x01000000 | rune);
        foreach (uint keysym in wanted[0].Keys.Where(k => k is < KeypadFirst or > KeypadLast && _unicode(k) == (uint)rune).Prepend(direct))
            if (wanted.All(table => table.TryGetValue(keysym, out int level) && (level <= 1 || level == 2 && table.ContainsKey(Level3Shift))))
                return (int)keysym;
        return null;
    }

    /// <summary>
    /// The layout in use, from GNOME's input sources; null when it cannot be told. GNOME Shell puts the sources into the
    /// keymap in their order, in groups of up to three when the language's own layout has to be added.
    /// </summary>
    internal static int? ActiveLayout(IReadOnlyList<string>? sources, IReadOnlyList<string>? mostRecent)
    {
        if (sources == null)
            return null;
        if (sources.Count <= 1)
            return 0;
        int at = mostRecent is { Count: > 0 } ? sources.ToList().IndexOf(mostRecent[0]) : 0;
        return sources.Count <= 3 && at >= 0 ? at : null;
    }

    /// <summary>The keymap XWayland got from the compositor; null without XWayland.</summary>
    internal static GnomeKeymap? Read()
    {
        try
        {
            nint display = XOpenDisplay(0);
            if (display == 0)
                return null;
            try
            {
                XDisplayKeycodes(display, out int first, out int last);
                return new GnomeKeymap(first, last, (key, layout, level) => (uint)XkbKeycodeToKeysym(display, (byte)key, layout, level), xkb_keysym_to_utf32);
            }
            finally
            {
                XCloseDisplay(display);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The characters, named so that there is no mistaking them.</summary>
    internal static string Name(IEnumerable<int> runes)
        => string.Join(", ", runes.Select(rune => $"'{(Rune.TryCreate(rune, out Rune r) ? r.ToString() : "?")}' (U+{rune:X4})"));

    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern int XDisplayKeycodes(nint display, out int first, out int last);
    [DllImport("libX11.so.6")] private static extern nuint XkbKeycodeToKeysym(nint display, byte key, int layout, int level);
    [DllImport("libxkbcommon.so.0")] private static extern uint xkb_keysym_to_utf32(uint keysym);
}
