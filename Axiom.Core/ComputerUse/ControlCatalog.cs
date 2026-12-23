using Malx_AI.ComputerUse;

namespace Axiom.Core.ComputerUse;

/// <summary>ComputerUseUiCatalog of the Windows app, over the controls a desktop reports: targets, regions, browser state.</summary>
internal static class ControlCatalog
{
    private const int MaxTargets = 160;

    public static IReadOnlyList<ComputerUseUiTarget> Targets(IReadOnlyList<ScreenControl> controls, Area screen)
    {
        var targets = new List<ComputerUseUiTarget>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ScreenControl control in controls)
        {
            if (!control.Showing || !control.Enabled || !IsClickable(control.Role))
                continue;
            string name = Name(control);
            Area bounds = control.Bounds;
            if (name.Length == 0 || bounds.Width < 8 || bounds.Height < 8 || !bounds.Overlaps(screen))
                continue;

            int centerX = Math.Clamp(bounds.X + bounds.Width / 2 - screen.X, 0, Math.Max(0, screen.Width - 1));
            int centerY = Math.Clamp(bounds.Y + bounds.Height / 2 - screen.Y, 0, Math.Max(0, screen.Height - 1));
            if (!seen.Add($"{control.Role}|{name}|{centerX}|{centerY}"))
                continue;
            targets.Add(new ComputerUseUiTarget
            {
                Name = name.Length <= 96 ? name : name[..96],
                Role = control.Role,
                Value = control.Password ? "" : Bound(control.Value, 2048),
                State = control.Selected is bool selected ? selected ? "selected" : "" : control.Checked is bool on ? on ? "on" : "off" : "",
                ImageX = centerX,
                ImageY = centerY,
                ImageWidth = bounds.Width,
                ImageHeight = bounds.Height,
            });
        }

        return targets.OrderBy(Priority).ThenBy(target => target.ImageY).ThenBy(target => target.ImageX).Take(MaxTargets)
            .Select((target, index) => new ComputerUseUiTarget
            {
                Id = ComputerUseTargetId.Create(index), Name = target.Name, Role = target.Role, Value = target.Value, State = target.State,
                ImageX = target.ImageX, ImageY = target.ImageY, ImageWidth = target.ImageWidth, ImageHeight = target.ImageHeight,
            }).ToList();
    }

    /// <summary>Where a control without a place is "clicked": this far above every screen, one step for each control.</summary>
    public const int NamedAt = -1_000_000;

    /// <summary>
    /// Targets for <see cref="IDesktop.PressesByName"/>: no place and no size, so no point on the picture can mean one of
    /// them. A name that two controls of a kind share is left out, because which one is meant could not be told.
    /// </summary>
    /// <param name="pressable">When given, receives the controls, and target i gets the place <see cref="NamedAt"/> - i.</param>
    public static IReadOnlyList<ComputerUseUiTarget> NamedTargets(IReadOnlyList<ScreenControl> controls, List<ScreenControl>? pressable = null)
    {
        static string Shown(ScreenControl control) => Name(control) is { Length: > 96 } name ? name[..96] : Name(control);
        var found = controls.Where(control => control.Showing && IsClickable(control.Role) && Name(control).Length > 0)
            .GroupBy(control => (control.Role, Shown(control))).Where(same => same.Count() == 1).Select(same => same.First())
            .Where(control => control.Enabled)
            .Select(control => (Control: control, Target: new ComputerUseUiTarget
            {
                Name = Shown(control),
                Role = control.Role,
                Value = control.Password ? "" : Bound(control.Value, 2048),
                State = control.Selected is bool selected ? selected ? "selected" : "" : control.Checked is bool on ? on ? "on" : "off" : "",
            }))
            .OrderBy(item => Priority(item.Target)).Take(MaxTargets).ToList();
        pressable?.AddRange(found.Select(item => item.Control));
        return found.Select((item, index) => new ComputerUseUiTarget
        {
            Id = ComputerUseTargetId.Create(index), Name = item.Target.Name, Role = item.Target.Role, Value = item.Target.Value, State = item.Target.State,
            ImageY = pressable == null ? 0 : NamedAt - index,
        }).ToList();
    }

    public static IReadOnlyList<ComputerUseUiRegion> Regions(IReadOnlyList<ScreenControl> controls, Area screen, Area window)
    {
        var regions = new List<ComputerUseUiRegion>();
        foreach (ScreenControl control in controls)
        {
            string name = Name(control);
            Area bounds = control.Bounds;
            if (control.Role is not ("Group" or "Pane" or "Document" or "Custom" or "Image")
                || !control.Showing || name.Length == 0 || bounds.Width <= 0 || bounds.Height <= 0 || !bounds.Overlaps(screen))
                continue;

            ComputerUseUiRegion? region = new()
            {
                Name = name,
                Role = control.Role,
                Left = Math.Clamp(bounds.X - screen.X, 0, Math.Max(0, screen.Width - 1)),
                Top = Math.Clamp(bounds.Y - screen.Y, 0, Math.Max(0, screen.Height - 1)),
                Right = Math.Clamp(bounds.X + bounds.Width - screen.X, 0, Math.Max(0, screen.Width - 1)),
                Bottom = Math.Clamp(bounds.Y + bounds.Height - screen.Y, 0, Math.Max(0, screen.Height - 1)),
            };
            if (window.Width > 0 && window.Height > 0)
                region = ComputerUseImageGeometry.ClipToWindow(region, window.X - screen.X, window.Y - screen.Y,
                    window.X + window.Width - screen.X, window.Y + window.Height - screen.Y);
            if (region != null)
                regions.Add(region);
            if (regions.Count >= 64)
                break;
        }
        return regions;
    }

    public static ComputerUseBrowserState? Browser(string windowTitle, IReadOnlyList<ScreenControl> controls)
    {
        string address = "", documentAddress = "", activeTab = "";
        bool addressHasFocus = false, documentError = false, sawTab = false;
        var tabs = new List<string>();
        var tabIds = new List<string>();
        foreach (ScreenControl control in controls)
        {
            if (control.Role == "TabItem")
            {
                sawTab = true;
                tabs.Add(control.Name.Trim().Length == 0 ? "(unnamed tab)" : Bound(control.Name.Trim(), 160));
                tabIds.Add(control.Id);
                if (control.Selected == true)
                    activeTab = control.Id;
                continue;
            }
            if (!control.Showing)
                continue;
            if (control.Role == "Document")
            {
                documentError |= IsErrorText(control.Name);
                if (ComputerUseBrowserVerification.TryGetAbsoluteHttpUrl(control.Address, out string loaded))
                    documentAddress = loaded;
            }
            if (control.Role == "Text")
                documentError |= IsErrorText(control.Name);
            if (control.Role != "Edit" || !LooksLikeAddressBar(control.Name))
                continue;
            address = control.Value.Trim();
            addressHasFocus = control.Focused;
        }

        // A tab strip alone is not a browser here: editors and file managers have tabs too, but no address or web document.
        if (string.IsNullOrWhiteSpace(address) && !(sawTab && documentAddress.Length > 0))
            return null;
        return new ComputerUseBrowserState
        {
            WindowTitle = Bound(windowTitle, 240),
            Address = Bound(address, 2048),
            DocumentAddress = Bound(documentAddress, 2048),
            AddressHasFocus = addressHasFocus,
            ActiveTabId = activeTab,
            TabIds = tabIds,
            TabTitles = tabs.Take(32).ToList(),
            HasTabTelemetry = sawTab,
            IsErrorPage = IsErrorText(windowTitle) || documentError,
        };
    }

    private static string Name(ScreenControl control)
    {
        string name = control.Name.Trim();
        // The account button names the person; the model needs the control, not the name.
        return name.StartsWith("Signed in as", StringComparison.OrdinalIgnoreCase) ? "Account" : name;
    }

    private static int Priority(ComputerUseUiTarget target)
    {
        string name = target.Name.Trim();
        if (string.Equals(name, "New tab", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (LooksLikeAddressBar(name))
            return 1;
        if (target.State.Length > 0 || target.Role is "Button" or "RadioButton")
            return 2;
        return target.Role == "TabItem" ? 3 : 4;
    }

    private static bool IsClickable(string role)
        => role is "Button" or "Hyperlink" or "MenuItem" or "TabItem" or "ListItem" or "TreeItem" or "ComboBox" or "Edit" or "CheckBox" or "RadioButton";

    // "Address and search bar" (Chromium), "Search with … or enter address" (Firefox), "Address" (Safari and others).
    private static bool LooksLikeAddressBar(string? name)
        => (name ?? "").Contains("address", StringComparison.OrdinalIgnoreCase) || (name ?? "").Contains("search bar", StringComparison.OrdinalIgnoreCase);

    private static bool IsErrorText(string? value)
    {
        string text = value ?? "";
        return text.Contains("page not found", StringComparison.OrdinalIgnoreCase)
            || text.Equals("404", StringComparison.OrdinalIgnoreCase)
            || text.Contains("404 -", StringComparison.OrdinalIgnoreCase)
            || text.Contains("This is not the web page you are looking for", StringComparison.OrdinalIgnoreCase)
            || text.Contains("site can't be reached", StringComparison.OrdinalIgnoreCase)
            || text.Contains("this site can’t be reached", StringComparison.OrdinalIgnoreCase)
            || text.Contains("server not found", StringComparison.OrdinalIgnoreCase);
    }

    private static string Bound(string value, int max) => value.Length <= max ? value : value[..max];
}
