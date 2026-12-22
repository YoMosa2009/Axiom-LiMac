using Avalonia;
using Avalonia.Media;
using Malx_AI;

namespace Axiom.Desktop;

/// <summary>Fills the app's brushes from the active palette, under the names MainWindow.xaml uses on Windows.</summary>
internal static class ThemeResources
{
    private static readonly (string Name, Func<AppThemePalette, string> Colour)[] Brushes =
    [
        ("NotebookBackgroundBrush", p => p.Background),
        ("NotebookSurfaceBrush", p => p.Surface),
        ("SurfaceRaisedBrush", p => p.SurfaceRaised),
        ("SurfaceHoverBrush", p => p.SurfaceHover),
        ("SurfaceSunkenBrush", p => p.SurfaceSunken),
        ("NotebookBorderBrush", p => p.Border),
        ("BorderStrongBrush", p => p.BorderStrong),
        ("NotebookTextBrush", p => p.Text),
        ("DarkSecondaryBrush", p => p.TextSecondary),
        ("MutedTextBrush", p => p.TextMuted),
        ("DisabledTextBrush", p => p.TextDisabled),
        ("PrimaryAccentBrush", p => p.Accent),
        ("AccentBrightBrush", p => p.AccentBright),
        ("AccentMutedBrush", p => p.AccentMuted),
        ("AccentSoftBrush", p => p.AccentSoft),
        ("OnAccentBrush", p => p.OnAccent),
        ("SuccessBrush", p => p.Success),
        ("WarningBrush", p => p.Warning),
        ("DangerBrush", p => p.Danger),
        // Names the Fluent theme uses for its own controls.
        ("TextControlBackgroundFocused", p => p.Surface),
        ("TextControlBackgroundPointerOver", p => p.Surface),
        ("TextControlForegroundFocused", p => p.Text),
        ("TextControlForegroundPointerOver", p => p.Text),
        ("TextControlBorderBrushFocused", p => p.Accent),
        ("TextControlBorderBrushPointerOver", p => p.BorderStrong),
        ("TextControlPlaceholderForeground", p => p.TextMuted),
        ("TextControlPlaceholderForegroundFocused", p => p.TextMuted),
        ("TextControlPlaceholderForegroundPointerOver", p => p.TextMuted),
        ("ComboBoxBackground", p => p.Surface),
        ("ComboBoxBackgroundPointerOver", p => p.SurfaceHover),
        ("ComboBoxBackgroundPressed", p => p.SurfaceHover),
        ("ComboBoxBorderBrush", p => p.Border),
        ("ComboBoxBorderBrushPointerOver", p => p.BorderStrong),
        ("ComboBoxForeground", p => p.Text),
        ("ComboBoxDropDownBackground", p => p.Surface),
        ("ComboBoxDropDownBorderBrush", p => p.BorderStrong),
        ("ComboBoxItemBackgroundPointerOver", p => p.SurfaceHover),
        ("SliderTrackValueFill", p => p.Accent),
        ("SliderTrackValueFillPointerOver", p => p.Accent),
        ("SliderTrackValueFillPressed", p => p.Accent),
        ("SliderThumbBackground", p => p.Accent),
        ("SliderThumbBackgroundPointerOver", p => p.Accent),
        ("SliderThumbBackgroundPressed", p => p.Accent),
        ("ComboBoxItemBackgroundSelected", p => p.AccentSoft),
        ("ComboBoxItemBackgroundSelectedPointerOver", p => p.AccentSoft),
        ("CheckBoxCheckBackgroundFillChecked", p => p.Accent),
        ("CheckBoxCheckBackgroundFillCheckedPointerOver", p => p.AccentBright),
        ("CheckBoxCheckBackgroundFillCheckedPressed", p => p.AccentMuted),
        ("CheckBoxCheckBackgroundStrokeCheckedPointerOver", p => p.AccentBright),
        ("CheckBoxCheckBackgroundStrokeCheckedPressed", p => p.AccentMuted),
        ("CheckBoxCheckGlyphForegroundChecked", p => p.OnAccent),
        ("CheckBoxCheckGlyphForegroundCheckedPointerOver", p => p.OnAccent),
        ("CheckBoxCheckGlyphForegroundCheckedPressed", p => p.OnAccent),
        ("MenuFlyoutPresenterBackground", p => p.Surface),
        ("MenuFlyoutPresenterBorderBrush", p => p.BorderStrong),
        ("FlyoutPresenterBackground", p => p.Surface),
        ("FlyoutBorderThemeBrush", p => p.BorderStrong),
        ("MenuFlyoutItemBackgroundPointerOver", p => p.SurfaceHover),
        ("MenuFlyoutItemForeground", p => p.Text),
    ];

    public static void Attach(Application app)
    {
        Fill();
        AppTheme.Changed += (_, _) => Fill();

        void Fill()
        {
            foreach ((string name, Func<AppThemePalette, string> colour) in Brushes)
                app.Resources[name] = new SolidColorBrush(Color.Parse(colour(AppTheme.Current)));
        }
    }
}
