using Axiom.Core.ComputerUse.Wayland;
using Xunit;

namespace Axiom.Core.Tests;

public class GnomeKeymapTests
{
    private const uint Shift = 0xffe1, Level3 = 0xfe03, Euro = 0x20ac, CyrillicA = 0x6c1;

    // Keys 10 to 13 on the first layout; key 12 also on a second one. Shift and AltGr have one layout, as real ones do.
    internal static GnomeKeymap Sample() => new(10, 20, (key, layout, level) => (key, layout, level) switch
    {
        (10, 0, 0) => Shift,
        (11, 0, 0) => Level3,
        (12, 0, 0) => 'e',
        (12, 0, 1) => 'E',
        (12, 0, 2) => Euro,
        (12, 0, 3) => 0xbd, // Shift and AltGr together: mutter does not press that.
        (12, 1, 0) => CyrillicA,
        (13, 0, 0) => 0xffb1, // The keypad's 1.
        (13, 1, 0) => '1',
        _ => 0,
    }, keysym => keysym switch { CyrillicA => 0x430, Euro => 0x20ac, 0xffb1 => '1', <= 0xff => keysym, _ => 0 });

    [Theory]
    [InlineData('e', 0, (int)'e')]
    [InlineData('E', 0, (int)'E')]
    [InlineData('\u20ac', 0, (int)Euro)] // The layout's own keysym, not 0x010020ac.
    [InlineData('\u0430', 1, (int)CyrillicA)]
    [InlineData('1', 1, (int)'1')]
    public void TheLayoutsOwnKeysymIsSent(char character, int layout, int keysym)
        => Assert.Equal(keysym, Sample().KeysymFor(character, layout));

    [Theory]
    [InlineData('\u00e9', 0)] // Not there at all.
    [InlineData('\u00bd', 0)] // Only behind Shift and AltGr.
    [InlineData('1', 0)] // Only on the keypad.
    [InlineData('e', 1)] // Only on the other layout.
    [InlineData('\u0430', 0)]
    public void WhatTheLayoutCannotTypeHasNoKeysym(char character, int layout)
        => Assert.Null(Sample().KeysymFor(character, layout));

    [Fact]
    public void WithTheActiveLayoutUnknownOnlyWhatEveryLayoutHasIsTyped()
    {
        Assert.Null(Sample().KeysymFor('e', null));
        Assert.Null(Sample().KeysymFor('\u0430', null));
    }

    [Fact]
    public void TheActiveLayoutComesFromTheInputSources()
    {
        Assert.Equal(0, GnomeKeymap.ActiveLayout([], []));
        Assert.Equal(0, GnomeKeymap.ActiveLayout(["xkb de"], null));
        Assert.Equal(1, GnomeKeymap.ActiveLayout(["xkb us", "xkb ru"], ["xkb ru", "xkb us"]));
        Assert.Equal(0, GnomeKeymap.ActiveLayout(["xkb us", "xkb ru"], []));
        Assert.Null(GnomeKeymap.ActiveLayout(["a", "b", "c", "d"], ["d"])); // More than one group of them.
        Assert.Null(GnomeKeymap.ActiveLayout(null, null));
    }
}
