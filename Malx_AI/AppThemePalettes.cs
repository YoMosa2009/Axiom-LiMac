using System;
using System.Collections.Generic;
using System.Linq;

namespace Malx_AI
{
    /// <summary>
    /// The colours one theme supplies, named by role rather than by hue so a palette swap keeps
    /// every surface, border and text level in the same relationship to each other.
    /// </summary>
    public sealed class AppThemePalette
    {
        public required string Id { get; init; }
        public required string DisplayName { get; init; }

        /// <summary>Window and page background — the darkest surface.</summary>
        public required string Background { get; init; }
        /// <summary>Cards, bubbles and the composer.</summary>
        public required string Surface { get; init; }
        /// <summary>A card sitting on another card (chips, inline tiles).</summary>
        public required string SurfaceRaised { get; init; }
        /// <summary>Hover fill for quiet controls.</summary>
        public required string SurfaceHover { get; init; }
        /// <summary>Wells and code panes that sit below the page surface.</summary>
        public required string SurfaceSunken { get; init; }

        public required string Border { get; init; }
        /// <summary>Border for a focused or emphasised control.</summary>
        public required string BorderStrong { get; init; }

        public required string Text { get; init; }
        public required string TextSecondary { get; init; }
        public required string TextMuted { get; init; }
        public required string TextDisabled { get; init; }

        public required string Accent { get; init; }
        /// <summary>Accent at full brightness: active labels, hovered accent glyphs.</summary>
        public required string AccentBright { get; init; }
        /// <summary>Accent dimmed for secondary emphasis.</summary>
        public required string AccentMuted { get; init; }
        /// <summary>Accent as a background tint behind accent text.</summary>
        public required string AccentSoft { get; init; }
        /// <summary>Text and glyphs drawn on top of a solid accent fill.</summary>
        public required string OnAccent { get; init; }

        public required string Success { get; init; }
        public required string Warning { get; init; }
        public required string Danger { get; init; }
    }

    /// <summary>The built-in palettes and the active one. No UI types here: every edition of the app uses this file.</summary>
    public static partial class AppTheme
    {
        public const string DefaultThemeId = "axiom-dark";
        public const string ThemeSettingKey = "app_theme_id";

        // Assigned lazily, not in a field initializer: static fields initialise in declaration
        // order, so reading Palettes from here would read it before it exists.
        private static AppThemePalette? _current;

        /// <summary>Raised after a palette is applied, for surfaces painted from code.</summary>
        public static event EventHandler? Changed;

        public static AppThemePalette Current => _current ??= Palettes[0];

        public static IReadOnlyList<AppThemePalette> Palettes { get; } =
        [
            new AppThemePalette
            {
                Id = DefaultThemeId,
                DisplayName = "Axiom Dark (default)",
                Background = "#171615",
                Surface = "#211F1D",
                SurfaceRaised = "#24211F",
                SurfaceHover = "#2A2826",
                SurfaceSunken = "#1C1A18",
                Border = "#302D2A",
                BorderStrong = "#4B4239",
                Text = "#EDE8E3",
                TextSecondary = "#B0A89F",
                TextMuted = "#8A8279",
                TextDisabled = "#70685F",
                Accent = "#B8924A",
                AccentBright = "#F5D591",
                AccentMuted = "#D8B56B",
                AccentSoft = "#3A3226",
                OnAccent = "#171615",
                Success = "#5FAF7D",
                Warning = "#E0A030",
                Danger = "#C96A5B"
            },
            new AppThemePalette
            {
                Id = "gruvbox-dark",
                DisplayName = "Gruvbox Dark",
                // Background, foreground and accent are the values from the Gruvbox palette; the
                // rest of the ramp follows Gruvbox's own greys so contrast stays even.
                Background = "#282828",
                Surface = "#32302F",
                SurfaceRaised = "#3C3836",
                SurfaceHover = "#45403D",
                SurfaceSunken = "#1D2021",
                Border = "#504945",
                BorderStrong = "#665C54",
                Text = "#EBDBB2",
                TextSecondary = "#D5C4A1",
                TextMuted = "#A89984",
                TextDisabled = "#7C6F64",
                Accent = "#458588",
                AccentBright = "#8EC07C",
                AccentMuted = "#83A598",
                AccentSoft = "#2F3B3C",
                OnAccent = "#1D2021",
                Success = "#B8BB26",
                Warning = "#FABD2F",
                Danger = "#FB4934"
            },
            new AppThemePalette
            {
                Id = "nord",
                DisplayName = "Nord",
                Background = "#2E3440",
                Surface = "#3B4252",
                SurfaceRaised = "#434C5E",
                SurfaceHover = "#4C566A",
                SurfaceSunken = "#272C36",
                Border = "#434C5E",
                BorderStrong = "#5E6A82",
                Text = "#ECEFF4",
                TextSecondary = "#D8DEE9",
                TextMuted = "#9AA5B8",
                TextDisabled = "#6B7689",
                Accent = "#88C0D0",
                AccentBright = "#8FBCBB",
                AccentMuted = "#81A1C1",
                AccentSoft = "#33414D",
                OnAccent = "#2E3440",
                Success = "#A3BE8C",
                Warning = "#EBCB8B",
                Danger = "#BF616A"
            },
            new AppThemePalette
            {
                Id = "dracula",
                DisplayName = "Dracula",
                Background = "#282A36",
                Surface = "#313341",
                SurfaceRaised = "#383A4A",
                SurfaceHover = "#414457",
                SurfaceSunken = "#21222C",
                Border = "#44475A",
                BorderStrong = "#5A5E78",
                Text = "#F8F8F2",
                TextSecondary = "#D6D6E0",
                TextMuted = "#A3A6BF",
                TextDisabled = "#6E7191",
                Accent = "#BD93F9",
                AccentBright = "#FF79C6",
                AccentMuted = "#CBA6F7",
                AccentSoft = "#3B3352",
                OnAccent = "#21222C",
                Success = "#50FA7B",
                Warning = "#F1FA8C",
                Danger = "#FF5555"
            },
            new AppThemePalette
            {
                Id = "tokyo-night",
                DisplayName = "Tokyo Night",
                Background = "#1A1B26",
                Surface = "#222436",
                SurfaceRaised = "#2A2D42",
                SurfaceHover = "#30344D",
                SurfaceSunken = "#16161E",
                Border = "#2F334D",
                BorderStrong = "#454B6E",
                Text = "#C0CAF5",
                TextSecondary = "#A9B1D6",
                TextMuted = "#787FA6",
                TextDisabled = "#565F89",
                Accent = "#7AA2F7",
                AccentBright = "#7DCFFF",
                AccentMuted = "#9AB3F5",
                AccentSoft = "#25304D",
                OnAccent = "#16161E",
                Success = "#9ECE6A",
                Warning = "#E0AF68",
                Danger = "#F7768E"
            },
            new AppThemePalette
            {
                Id = "catppuccin-mocha",
                DisplayName = "Catppuccin Mocha",
                Background = "#1E1E2E",
                Surface = "#262637",
                SurfaceRaised = "#2E2E42",
                SurfaceHover = "#36364C",
                SurfaceSunken = "#181825",
                Border = "#313244",
                BorderStrong = "#45475A",
                Text = "#CDD6F4",
                TextSecondary = "#BAC2DE",
                TextMuted = "#9399B2",
                TextDisabled = "#6C7086",
                Accent = "#CBA6F7",
                AccentBright = "#F5C2E7",
                AccentMuted = "#B4BEFE",
                AccentSoft = "#352F4A",
                OnAccent = "#1E1E2E",
                Success = "#A6E3A1",
                Warning = "#F9E2AF",
                Danger = "#F38BA8"
            },
            new AppThemePalette
            {
                Id = "rose-pine",
                DisplayName = "Rosé Pine",
                Background = "#191724",
                Surface = "#1F1D2E",
                SurfaceRaised = "#26233A",
                SurfaceHover = "#2A2740",
                SurfaceSunken = "#13111C",
                Border = "#2A273F",
                BorderStrong = "#403D52",
                Text = "#E0DEF4",
                TextSecondary = "#C4C0DE",
                TextMuted = "#908CAA",
                TextDisabled = "#6E6A86",
                Accent = "#EBBCBA",
                AccentBright = "#F6C177",
                AccentMuted = "#C4A7E7",
                AccentSoft = "#3A2E36",
                OnAccent = "#191724",
                Success = "#9CCFD8",
                Warning = "#F6C177",
                Danger = "#EB6F92"
            },
            new AppThemePalette
            {
                Id = "solarized-dark",
                DisplayName = "Solarized Dark",
                Background = "#002B36",
                Surface = "#073642",
                SurfaceRaised = "#0B3F4C",
                SurfaceHover = "#124B59",
                SurfaceSunken = "#00222B",
                Border = "#16505E",
                BorderStrong = "#2A6573",
                Text = "#EEE8D5",
                TextSecondary = "#C9C6B4",
                TextMuted = "#93A1A1",
                TextDisabled = "#657B83",
                Accent = "#268BD2",
                AccentBright = "#2AA198",
                AccentMuted = "#6C71C4",
                AccentSoft = "#0D3B52",
                OnAccent = "#002B36",
                Success = "#859900",
                Warning = "#B58900",
                Danger = "#DC322F"
            },
            new AppThemePalette
            {
                Id = "everforest",
                DisplayName = "Everforest",
                Background = "#2D353B",
                Surface = "#343F44",
                SurfaceRaised = "#3D484D",
                SurfaceHover = "#475258",
                SurfaceSunken = "#232A2E",
                Border = "#475258",
                BorderStrong = "#5A666C",
                Text = "#D3C6AA",
                TextSecondary = "#C2B79C",
                TextMuted = "#9DA9A0",
                TextDisabled = "#7A8478",
                Accent = "#A7C080",
                AccentBright = "#DBBC7F",
                AccentMuted = "#83C092",
                AccentSoft = "#38433A",
                OnAccent = "#232A2E",
                Success = "#A7C080",
                Warning = "#DBBC7F",
                Danger = "#E67E80"
            },
            new AppThemePalette
            {
                Id = "midnight-blue",
                DisplayName = "Midnight Blue",
                Background = "#0F1420",
                Surface = "#161D2C",
                SurfaceRaised = "#1B2336",
                SurfaceHover = "#212B40",
                SurfaceSunken = "#0B1019",
                Border = "#253049",
                BorderStrong = "#37456A",
                Text = "#E6ECF7",
                TextSecondary = "#B8C3D9",
                TextMuted = "#8592AD",
                TextDisabled = "#5E6A85",
                Accent = "#5B8DEF",
                AccentBright = "#9DBCFF",
                AccentMuted = "#7FA3E8",
                AccentSoft = "#1E2B47",
                OnAccent = "#0F1420",
                Success = "#4FBF8A",
                Warning = "#E5B454",
                Danger = "#E06C75"
            },
            new AppThemePalette
            {
                Id = "ember",
                DisplayName = "Ember",
                Background = "#1A1412",
                Surface = "#241C19",
                SurfaceRaised = "#2B211D",
                SurfaceHover = "#332724",
                SurfaceSunken = "#140F0D",
                Border = "#3A2C27",
                BorderStrong = "#55403A",
                Text = "#F2E6DF",
                TextSecondary = "#CDBBB1",
                TextMuted = "#9C8A80",
                TextDisabled = "#715F56",
                Accent = "#E2683C",
                AccentBright = "#FFA07A",
                AccentMuted = "#D98B6A",
                AccentSoft = "#40261C",
                OnAccent = "#1A1412",
                Success = "#7DBE7A",
                Warning = "#E8B04A",
                Danger = "#E25A4E"
            },
            new AppThemePalette
            {
                Id = "graphite",
                DisplayName = "Graphite",
                Background = "#161718",
                Surface = "#1F2022",
                SurfaceRaised = "#25272A",
                SurfaceHover = "#2C2E31",
                SurfaceSunken = "#121314",
                Border = "#323438",
                BorderStrong = "#4A4D52",
                Text = "#ECEDEE",
                TextSecondary = "#BCBFC4",
                TextMuted = "#8D9096",
                TextDisabled = "#65686E",
                Accent = "#A9B1BC",
                AccentBright = "#E3E7EC",
                AccentMuted = "#C3C9D1",
                AccentSoft = "#2E3238",
                OnAccent = "#161718",
                Success = "#6CBF8E",
                Warning = "#D9A944",
                Danger = "#D96B6B"
            }
        ];

        public static AppThemePalette Resolve(string? themeId)
            => Palettes.FirstOrDefault(p => string.Equals(p.Id, themeId, StringComparison.OrdinalIgnoreCase))
                ?? Palettes[0];
    }
}
