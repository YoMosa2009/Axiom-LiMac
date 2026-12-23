using System.Diagnostics;
using static Axiom.Core.ComputerUse.Mac.Native;

namespace Axiom.Core.ComputerUse.Mac;

/// <summary>The controls of one program through AXUIElement. Dispose releases every element read.</summary>
internal sealed unsafe class MacAccessibility : IDisposable
{
    private const int MaxNodes = 1500;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);
    private readonly nint _application;
    private readonly List<nint> _owned = [];

    public MacAccessibility(int process)
    {
        _application = process > 0 ? AXUIElementCreateApplication(process) : 0;
        if (_application != 0)
        {
            _owned.Add(_application);
            AXUIElementSetMessagingTimeout(_application, 1);
        }
    }

    public void Dispose()
    {
        foreach (nint value in _owned)
            CFRelease(value);
        _owned.Clear();
    }

    private nint Copy(nint element, string attribute)
    {
        if (element == 0)
            return 0;
        nint name = Text(attribute);
        try
        {
            if (AXUIElementCopyAttributeValue(element, name, out nint value) != 0 || value == 0)
                return 0;
            _owned.Add(value);
            return value;
        }
        finally
        {
            CFRelease(name);
        }
    }

    private string String(nint element, string attribute)
    {
        nint value = Copy(element, attribute);
        if (value == 0)
            return "";
        if (CFGetTypeID(value) == CFURLGetTypeID())
            return Read(CFURLGetString(value));
        return Read(value);
    }

    private bool? Bool(nint element, string attribute)
    {
        nint value = Copy(element, attribute);
        if (value == 0)
            return null;
        if (CFGetTypeID(value) == CFBooleanGetTypeID())
            return CFBooleanGetValue(value) != 0;
        return CFGetTypeID(value) == CFNumberGetTypeID() ? Number(value) != 0 : null;
    }

    private IEnumerable<nint> Elements(nint element, string attribute)
    {
        nint array = Copy(element, attribute);
        if (array == 0)
            yield break;
        nint count = Math.Min(CFArrayGetCount(array), 400);
        for (nint i = 0; i < count; i++)
            yield return CFArrayGetValueAtIndex(array, i);
    }

    private nint Window(string title)
    {
        var windows = Elements(_application, "AXWindows").ToList();
        return windows.FirstOrDefault(window => title.Length > 0 && String(window, "AXTitle") == title) is var named && named != 0 ? named
            : Copy(_application, "AXFocusedWindow") is var focused && focused != 0 ? focused : windows.FirstOrDefault();
    }

    private static nint Boolean(bool value) => System.Runtime.InteropServices.Marshal.ReadIntPtr(System.Runtime.InteropServices.NativeLibrary.GetExport(
        System.Runtime.InteropServices.NativeLibrary.Load("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation"), value ? "kCFBooleanTrue" : "kCFBooleanFalse"));

    private static bool Set(nint element, string attribute, bool value)
    {
        if (element == 0)
            return false;
        nint name = Text(attribute);
        try { return AXUIElementSetAttributeValue(element, name, Boolean(value)) == 0; }
        finally { CFRelease(name); }
    }

    public bool IsFront => Bool(_application, "AXFrontmost") == true;

    /// <summary>Asks for the program to come to the front. Since macOS 14 a program in the background may not do that itself.</summary>
    public void BringToFront() => Set(_application, "AXFrontmost", true);

    /// <summary>
    /// Chrome, its relatives and Electron programs show what is in their pages only to a program that says it reads the
    /// screen. True when this changed that.
    /// </summary>
    public bool ShowPages(bool show)
    {
        bool changed = Bool(_application, "AXEnhancedUserInterface") != show && Set(_application, "AXEnhancedUserInterface", show);
        return Set(_application, "AXManualAccessibility", show) || changed; // Electron's own name for it.
    }

    public bool FocusOn(ScreenControl control) => control.Handle is nint element && Set(element, "AXFocused", true);

    public void Raise(string title)
    {
        nint window = Window(title);
        if (window == 0)
            return;
        nint raise = Text("AXRaise");
        Set(window, "AXMinimized", false);
        AXUIElementPerformAction(window, raise);
        CFRelease(raise);
    }

    public bool HasMinimizedWindow() => Elements(_application, "AXWindows").Any(window => Bool(window, "AXMinimized") == true);

    public FocusKind Focus()
    {
        nint element = Copy(_application, "AXFocusedUIElement");
        if (element == 0)
            return FocusKind.Unknown;
        string role = String(element, "AXRole"), subrole = String(element, "AXSubrole"), description = String(element, "AXDescription");
        if (subrole == "AXSecureTextField")
            return FocusKind.Password;
        if (subrole.Contains("Terminal", StringComparison.OrdinalIgnoreCase) || description.StartsWith("Terminal", StringComparison.OrdinalIgnoreCase))
            return FocusKind.Terminal;
        return role is "" or "AXWindow" or "AXWebArea" or "AXGroup" or "AXUnknown" ? FocusKind.Unknown : FocusKind.Normal;
    }

    private static string? RoleName(string role, string subrole) => role switch
    {
        "AXButton" or "AXMenuButton" => "Button",
        "AXLink" => "Hyperlink",
        "AXMenuItem" or "AXMenuBarItem" => "MenuItem",
        "AXRadioButton" => subrole == "AXTabButton" ? "TabItem" : "RadioButton",
        "AXRow" => subrole == "AXOutlineRow" ? "TreeItem" : "ListItem",
        "AXPopUpButton" or "AXComboBox" => "ComboBox",
        "AXTextField" or "AXTextArea" => "Edit",
        "AXCheckBox" => "CheckBox",
        "AXWebArea" => "Document",
        "AXGroup" => "Group",
        "AXSplitGroup" or "AXScrollArea" => "Pane",
        "AXImage" => "Image",
        "AXStaticText" or "AXHeading" => "Text",
        _ => null,
    };

    public IReadOnlyList<ScreenControl> Controls(string title)
    {
        var controls = new List<ScreenControl>();
        nint window = Window(title);
        if (window == 0)
            return controls;
        var queue = new Queue<(nint Element, bool InDocument)>([(window, false)]);
        var clock = Stopwatch.StartNew();
        for (int visited = 0; queue.Count > 0 && visited < MaxNodes && clock.Elapsed < Budget; visited++)
        {
            (nint element, bool inDocument) = queue.Dequeue();
            string rawRole = String(element, "AXRole");
            foreach (nint child in Elements(element, "AXChildren"))
                queue.Enqueue((child, inDocument || rawRole == "AXWebArea"));
            if (visited == 0)
                continue;
            string subrole = String(element, "AXSubrole");
            if (RoleName(rawRole, subrole) is not { } role)
                continue;

            string name = String(element, "AXTitle");
            if (name.Length == 0)
                name = String(element, "AXDescription");
            bool password = subrole == "AXSecureTextField";
            string value = role == "Edit" && !password ? String(element, "AXValue") : "";
            if (role == "Text" && name.Length == 0)
                name = String(element, "AXValue");

            Area bounds = default;
            nint position = Copy(element, "AXPosition"), size = Copy(element, "AXSize");
            Point at = default, extent = default;
            if (position != 0 && size != 0 && AXValueGetValue(position, 1, &at) != 0 && AXValueGetValue(size, 2, &extent) != 0)
                bounds = new Area((int)at.X, (int)at.Y, (int)extent.X, (int)extent.Y);

            controls.Add(new ScreenControl(role, name, bounds)
            {
                Value = value,
                Address = role == "Document" ? String(element, "AXURL") : "",
                Enabled = Bool(element, "AXEnabled") != false,
                Showing = bounds is { Width: > 0, Height: > 0 },
                Selected = role is "TabItem" or "RadioButton" ? Bool(element, "AXValue") : role is "ListItem" or "TreeItem" ? Bool(element, "AXSelected") : null,
                Checked = role == "CheckBox" ? Bool(element, "AXValue") : null,
                Focused = Bool(element, "AXFocused") == true,
                Editable = role == "Edit",
                Password = password,
                InDocument = inDocument,
                // The same control gives the same hash each time it is read.
                Id = CFHash(element).ToString("x"),
                Handle = element,
            });
        }
        return controls;
    }

    public bool Invoke(ScreenControl control)
    {
        if (control.Handle is not nint element)
            return false;
        nint press = Text("AXPress");
        try { return AXUIElementPerformAction(element, press) == 0; }
        finally { CFRelease(press); }
    }

    public bool SetValue(ScreenControl control, string value)
    {
        if (control.Handle is not nint element || control.Password || !control.Editable)
            return false;
        nint attribute = Text("AXValue"), text = Text(value);
        try
        {
            if (AXUIElementSetAttributeValue(element, attribute, text) != 0)
                return false;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                if (String(element, "AXValue") == value)
                    return true;
                Thread.Sleep(100);
            }
            return false;
        }
        finally
        {
            CFRelease(attribute);
            CFRelease(text);
        }
    }
}
