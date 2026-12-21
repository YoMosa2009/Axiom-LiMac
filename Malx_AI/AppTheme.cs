using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Malx_AI
{
    /// <summary>
    /// Applies a palette across the running app.
    /// </summary>
    /// <remarks>
    /// Applying a palette replaces the brush entries in <c>Application.Resources</c>. WPF freezes
    /// the Freezables that dictionary holds, so recolouring a brush in place is impossible; every
    /// palette reference in XAML is therefore a <c>DynamicResource</c>, which re-resolves when the
    /// entry is replaced. That is what lets a theme change apply without a restart.
    /// </remarks>
    public static partial class AppTheme
    {
        /// <summary>Colour for one palette slot in the active theme.</summary>
        public static Color Color(Func<AppThemePalette, string> slot)
            => ParseColor(slot(Current));

        /// <summary>Cached brush for one palette slot in the active theme.</summary>
        public static SolidColorBrush Brush(Func<AppThemePalette, string> slot)
            => AppBrushCache.Get(Color(slot));

        // The default palette doubles as the token set for code-painted colours: a hex that
        // matches a slot in Axiom Dark resolves to that slot in whatever theme is active, and
        // anything else (status hues, one-off colours) is used as written.
        private static readonly Dictionary<string, Func<AppThemePalette, string>> DefaultHexSlots =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["#171615"] = p => p.Background,
                ["#211F1D"] = p => p.Surface,
                ["#24211F"] = p => p.SurfaceRaised,
                ["#2A2826"] = p => p.SurfaceHover,
                ["#2D2926"] = p => p.SurfaceHover,
                ["#1C1A18"] = p => p.SurfaceSunken,
                ["#302D2A"] = p => p.Border,
                ["#36312D"] = p => p.Border,
                ["#3A3631"] = p => p.Border,
                ["#4B4239"] = p => p.BorderStrong,
                ["#4A443D"] = p => p.BorderStrong,
                ["#4A4035"] = p => p.BorderStrong,
                ["#EDE8E3"] = p => p.Text,
                ["#DCD5CB"] = p => p.Text,
                ["#B0A89F"] = p => p.TextSecondary,
                ["#BFB6AA"] = p => p.TextSecondary,
                ["#A69D92"] = p => p.TextSecondary,
                ["#8A8279"] = p => p.TextMuted,
                ["#70685F"] = p => p.TextDisabled,
                ["#665F58"] = p => p.TextDisabled,
                ["#B8924A"] = p => p.Accent,
                ["#F5D591"] = p => p.AccentBright,
                ["#D8B56B"] = p => p.AccentMuted,
                ["#3A3226"] = p => p.AccentSoft,
                ["#2A241B"] = p => p.AccentSoft,
                ["#5FAF7D"] = p => p.Success,
                ["#22C55E"] = p => p.Success,
                ["#E0A030"] = p => p.Warning,
                ["#C96A5B"] = p => p.Danger,
                ["#FF3B3B"] = p => p.Danger,
            };

        /// <summary>Brush for a colour written as a default-palette hex, mapped to the active theme.</summary>
        public static SolidColorBrush Brush(string colorText)
        {
            if (!string.IsNullOrWhiteSpace(colorText)
                && DefaultHexSlots.TryGetValue(colorText.Trim(), out Func<AppThemePalette, string>? slot))
            {
                return AppBrushCache.Get(ParseColor(slot(Current)));
            }

            return AppBrushCache.Get(colorText);
        }

        public static void Apply(string? themeId) => Apply(Resolve(themeId));

        public static void Apply(AppThemePalette palette)
        {
            ArgumentNullException.ThrowIfNull(palette);
            AppThemePalette previous = _current ?? Palettes[0];
            _current = palette;

            ResourceDictionary? resources = Application.Current?.Resources;
            if (resources == null)
                return;

            SetBrush(resources, "NotebookBackgroundBrush", palette.Background);
            SetBrush(resources, "DarkSidebarBrush", palette.Surface);
            SetBrush(resources, "NotebookSurfaceBrush", palette.Surface);
            SetBrush(resources, "AiMessageBrush", palette.Surface);
            SetBrush(resources, "SurfaceRaisedBrush", palette.SurfaceRaised);
            SetBrush(resources, "SurfaceHoverBrush", palette.SurfaceHover);
            SetBrush(resources, "SurfaceSunkenBrush", palette.SurfaceSunken);
            SetBrush(resources, "NotebookBorderBrush", palette.Border);
            SetBrush(resources, "BorderStrongBrush", palette.BorderStrong);
            SetBrush(resources, "NotebookTextBrush", palette.Text);
            SetBrush(resources, "DarkSecondaryBrush", palette.TextSecondary);
            SetBrush(resources, "MutedTextBrush", palette.TextMuted);
            SetBrush(resources, "DisabledTextBrush", palette.TextDisabled);
            SetBrush(resources, "PrimaryAccentBrush", palette.Accent);
            SetBrush(resources, "AccentBrightBrush", palette.AccentBright);
            SetBrush(resources, "AccentMutedBrush", palette.AccentMuted);
            SetBrush(resources, "AccentSoftBrush", palette.AccentSoft);
            SetBrush(resources, "OnAccentBrush", palette.OnAccent);
            SetBrush(resources, "SuccessBrush", palette.Success);
            SetBrush(resources, "WarningBrush", palette.Warning);
            SetBrush(resources, "DangerBrush", palette.Danger);

            SetColor(resources, "DarkBackground", palette.Background);
            SetColor(resources, "DarkText", palette.Text);
            SetColor(resources, "DarkSecondary", palette.TextSecondary);
            SetColor(resources, "DarkSidebar", palette.Background);
            SetColor(resources, "PrimaryAccent", palette.Accent);

            if (!ReferenceEquals(previous, palette))
                RecolorOpenWindows(previous, palette);
            PrepareLoadTimeRecolor(palette);

            Changed?.Invoke(null, EventArgs.Empty);
        }

        private static string[] Slots(AppThemePalette p) =>
        [
            p.Background, p.Surface, p.SurfaceRaised, p.SurfaceHover, p.SurfaceSunken,
            p.Border, p.BorderStrong, p.Text, p.TextSecondary, p.TextMuted, p.TextDisabled,
            p.Accent, p.AccentBright, p.AccentMuted, p.AccentSoft, p.OnAccent,
            p.Success, p.Warning, p.Danger
        ];

        private static readonly DependencyProperty[] PaintedProperties =
        [
            Control.BackgroundProperty, Control.ForegroundProperty, Control.BorderBrushProperty,
            Panel.BackgroundProperty, Border.BackgroundProperty, Border.BorderBrushProperty,
            TextBlock.BackgroundProperty, System.Windows.Shapes.Shape.FillProperty,
            System.Windows.Shapes.Shape.StrokeProperty
        ];

        /// <summary>
        /// Swaps colours painted from code for the same slot in the new theme, in every open
        /// window, so nothing waits for a click to re-run the code that painted it.
        /// Colours set through DynamicResource already follow and are left alone.
        /// </summary>
        private static void RecolorOpenWindows(AppThemePalette previous, AppThemePalette next)
        {
            Application? app = Application.Current;
            if (app == null)
                return;

            try
            {
                string[] defaults = Slots(Palettes[0]);
                Dictionary<uint, uint> map = AppThemeRecolorMap.Build(Slots(previous), Slots(next), defaults, DefaultAliases(defaults));
                if (map.Count == 0)
                    return;

                var seen = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
                foreach (Window window in app.Windows)
                    Recolor(window, map, seen);
            }
            catch (Exception)
            {
                // Recolouring is cosmetic; a failure must never break the theme switch itself.
            }
        }

        private static void Recolor(DependencyObject node, Dictionary<uint, uint> map, HashSet<DependencyObject> seen)
        {
            if (!seen.Add(node))
                return;

            RecolorOne(node, map);

            if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
            {
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                    Recolor(VisualTreeHelper.GetChild(node, i), map, seen);
            }

            // Logical children reach content that is not in the visual tree right now, such as
            // a tab that has not been shown.
            if (node is FrameworkElement or FrameworkContentElement)
            {
                foreach (object child in LogicalTreeHelper.GetChildren(node))
                {
                    if (child is DependencyObject dependencyChild)
                        Recolor(dependencyChild, map, seen);
                }
            }
        }

        private static void RecolorOne(DependencyObject node, Dictionary<uint, uint> map)
        {
            foreach (DependencyProperty property in PaintedProperties)
            {
                // Only a brush set directly on the element: a DynamicResource or binding is an
                // expression here, not a brush, and is skipped.
                if (node.ReadLocalValue(property) is not SolidColorBrush brush)
                    continue;

                Color color = brush.Color;
                uint argb = ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
                if (!map.TryGetValue(argb, out uint target))
                    continue;

                Color replacement = System.Windows.Media.Color.FromArgb(
                    (byte)(target >> 24), (byte)(target >> 16), (byte)(target >> 8), (byte)target);
                node.SetValue(property, brush.Opacity >= 1.0
                    ? AppBrushCache.Get(replacement)
                    : new SolidColorBrush(replacement) { Opacity = brush.Opacity });
            }
        }

        private static Dictionary<uint, uint>? _defaultToCurrent;
        private static bool _loadHandlerRegistered;

        private static List<KeyValuePair<string, int>> DefaultAliases(string[] defaults)
        {
            var aliases = new List<KeyValuePair<string, int>>();
            foreach (KeyValuePair<string, Func<AppThemePalette, string>> alias in DefaultHexSlots)
            {
                int index = Array.FindIndex(defaults, value => string.Equals(value, alias.Value(Palettes[0]), StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                    aliases.Add(new KeyValuePair<string, int>(alias.Key, index));
            }
            return aliases;
        }

        /// <summary>
        /// Elements created after the switch (a new chat card, a dialog, a menu) are built from
        /// XAML and code written in the default palette. Each one is recoloured as it loads, so
        /// the theme also holds for things that did not exist when it was picked.
        /// </summary>
        private static void PrepareLoadTimeRecolor(AppThemePalette palette)
        {
            try
            {
                string[] defaults = Slots(Palettes[0]);
                Dictionary<uint, uint> map = ReferenceEquals(palette, Palettes[0])
                    ? new Dictionary<uint, uint>()
                    : AppThemeRecolorMap.Build(defaults, Slots(palette), defaults, DefaultAliases(defaults));
                _defaultToCurrent = map.Count == 0 ? null : map;

                if (_defaultToCurrent != null && !_loadHandlerRegistered)
                {
                    EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
                        new RoutedEventHandler(OnAnyElementLoaded), handledEventsToo: true);
                    _loadHandlerRegistered = true;
                }
            }
            catch (Exception)
            {
                _defaultToCurrent = null;
            }
        }

        private static void OnAnyElementLoaded(object sender, RoutedEventArgs e)
        {
            Dictionary<uint, uint>? map = _defaultToCurrent;
            if (map != null && sender is DependencyObject element)
                RecolorOne(element, map);
        }

        private static void SetBrush(ResourceDictionary resources, string key, string colorText)
        {
            Color color = ParseColor(colorText);
            if (resources[key] is SolidColorBrush existing && existing.Color == color)
                return;

            // The entry is replaced rather than recoloured: WPF freezes the Freezables held in
            // Application.Resources, so the brush instance itself can never be edited. Every
            // palette reference in XAML is a DynamicResource, which re-resolves on replacement.
            resources[key] = new SolidColorBrush(color);
        }

        private static void SetColor(ResourceDictionary resources, string key, string colorText)
        {
            if (resources.Contains(key))
                resources[key] = ParseColor(colorText);
        }

        private static Color ParseColor(string colorText)
        {
            try
            {
                return (Color)ColorConverter.ConvertFromString(colorText);
            }
            catch (Exception)
            {
                return Colors.Magenta; // Loud on purpose: a bad palette entry should be obvious.
            }
        }
    }
}
