using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace Axiom.Core.ComputerUse.X11;

/// <summary>Reads a program's controls over AT-SPI, the accessibility bus of Linux desktops.</summary>
internal sealed class AtSpi : IDisposable
{
    private const string Accessible = "org.a11y.atspi.Accessible", Registry = "org.a11y.atspi.Registry", RootPath = "/org/a11y/atspi/accessible/root";
    private const int MaxNodes = 1500, MaxChildren = 400;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3), CallLimit = TimeSpan.FromSeconds(1);

    private sealed record Node(string Bus, string Path);

    private readonly string? _session;
    private DBusConnection? _bus;

    /// <param name="session">The address of the session bus, when not the usual one.</param>
    public AtSpi(string? session = null) => _session = session ?? DBusAddress.Session;

    /// <summary>For tests, whose stand-in programs all live in one process.</summary>
    internal Func<string, int>? ProcessOf { get; init; }

    /// <summary>One window of one program, and whether it says it is the active one.</summary>
    internal sealed record TopLevel(string Id, string App, string Title, int ProcessId, bool Active, bool Showing)
    {
        /// <summary>Width and height, when asked for. Its place is not known on Wayland.</summary>
        public (int Width, int Height) Size { get; init; }
    }

    /// <summary>
    /// Something GNOME Shell draws, where it is on the screen: a program's window, the desktop background, or a part of the
    /// shell itself (top bar, dock, notification, dialog).
    /// </summary>
    internal sealed record StagePart(StageKind Kind, Area Area);
    internal enum StageKind { Shell, Background, Window }

    /// <summary>
    /// Where the window coordinates of controls begin on the screen. Null: the screen position of a window is not known
    /// (Wayland), so controls get no bounds. Not set: AT-SPI's own screen coordinates (X11).
    /// </summary>
    internal readonly record struct Origin((int X, int Y)? At);

    public void Dispose() => _bus?.Dispose();

    // ── Calls ──────────────────────────────────────────────────────────
    // The callers block the UI thread, so the work runs on the thread pool and every call has a time limit.

    private static T Wait<T>(Func<Task<T>> call) => Task.Run(call).WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult();

    private async Task<DBusConnection?> ConnectAsync()
    {
        if (_bus != null)
            return _bus;
        if (_session is not { } session)
            return null;
        string address;
        using (var sessionBus = new DBusConnection(session))
        {
            await sessionBus.ConnectAsync().AsTask().WaitAsync(CallLimit).ConfigureAwait(false);
            await AccessibilitySwitch.OnAsync(sessionBus, session).ConfigureAwait(false);
            address = await CallAsync(sessionBus, "org.a11y.Bus", "/org/a11y/bus", "org.a11y.Bus", "GetAddress", null, null,
                static (Message m, object? _) => m.GetBodyReader().ReadString()).ConfigureAwait(false);
        }
        var bus = new DBusConnection(address);
        await bus.ConnectAsync().AsTask().WaitAsync(CallLimit).ConfigureAwait(false);
        return _bus = bus;
    }

    private delegate void Body(ref MessageWriter writer);

    private static async Task<T> CallAsync<T>(DBusConnection bus, string destination, string path, string face, string member,
        string? signature, Body? body, MessageValueReader<T> read)
    {
        MessageBuffer Message()
        {
            MessageWriter writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader(destination, path, face, member, signature);
            body?.Invoke(ref writer);
            MessageBuffer buffer = writer.CreateMessage();
            writer.Dispose();
            return buffer;
        }
        return await bus.CallMethodAsync(Message(), read, null).WaitAsync(CallLimit).ConfigureAwait(false);
    }

    private Task<T> OnAsync<T>(Node node, string face, string member, MessageValueReader<T> read, string? signature = null, Body? body = null)
        => CallAsync(_bus!, node.Bus, node.Path, face, member, signature, body, read);

    private static List<Node> ReadNodes(Message m, object? _)
    {
        Reader reader = m.GetBodyReader();
        var nodes = new List<Node>();
        ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(end) && nodes.Count < MaxChildren)
        {
            reader.AlignStruct();
            nodes.Add(new Node(reader.ReadString(), reader.ReadObjectPath().ToString()));
        }
        return nodes;
    }

    private async Task<List<Node>> ChildrenAsync(Node node)
    {
        List<Node> children = await OnAsync(node, Accessible, "GetChildren", ReadNodes).ConfigureAwait(false);
        if (!children.Any(IsNull))
            return children;
        // Chromium builds its tree only for a program that asks for more than names, as screen readers do. Until then it
        // answers with empty places.
        await OrAsync(OnAsync(node, Accessible, "GetRelationSet", static (Message m, object? _) => true), false).ConfigureAwait(false);
        for (int attempt = 0; attempt < 5 && children.Any(IsNull); attempt++)
        {
            await Task.Delay(100).ConfigureAwait(false);
            children = await OnAsync(node, Accessible, "GetChildren", ReadNodes).ConfigureAwait(false);
        }
        children.RemoveAll(IsNull);
        return children;
    }

    private static bool IsNull(Node node) => node.Path.EndsWith("/null", StringComparison.Ordinal);

    private Task<uint> RoleAsync(Node node) => OnAsync(node, Accessible, "GetRole", static (Message m, object? _) => m.GetBodyReader().ReadUInt32());

    private Task<ulong> StatesAsync(Node node) => OnAsync(node, Accessible, "GetState", static (Message m, object? _) =>
    {
        Reader reader = m.GetBodyReader();
        uint[] words = reader.ReadArrayOfUInt32();
        return (words.Length > 0 ? words[0] : 0UL) | (words.Length > 1 ? (ulong)words[1] << 32 : 0);
    });

    private async Task<string> TextAsync(Node node)
    {
        Task<string> UpTo(int end) => OnAsync(node, "org.a11y.atspi.Text", "GetText", static (Message m, object? _) => m.GetBodyReader().ReadString(), "ii",
            (ref MessageWriter w) => { w.WriteInt32(0); w.WriteInt32(end); });

        string text = await UpTo(-1).ConfigureAwait(false);
        if (text.Length > 0)
            return text;
        // GTK 4 up to 4.18 does not take -1 for the end.
        int length = await OrAsync(OnAsync(node, "org.freedesktop.DBus.Properties", "Get", static (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetInt32(), "ss",
            (ref MessageWriter w) =>
            {
                w.WriteString("org.a11y.atspi.Text");
                w.WriteString("CharacterCount");
            }), 0).ConfigureAwait(false);
        return length > 0 ? await UpTo(length).ConfigureAwait(false) : "";
    }

    private Task<string> NameAsync(Node node) => OnAsync(node, "org.freedesktop.DBus.Properties", "Get",
        static (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetString(), "ss", (ref MessageWriter w) =>
        {
            w.WriteString(Accessible);
            w.WriteString("Name");
        });

    private Task<Area> ExtentsAsync(Node node, uint coordinates = 0) => OnAsync(node, "org.a11y.atspi.Component", "GetExtents", static (Message m, object? _) =>
    {
        Reader reader = m.GetBodyReader();
        reader.AlignStruct();
        return new Area(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
    }, "u", (ref MessageWriter w) => w.WriteUInt32(coordinates)); // 0 screen, 1 window

    private static async Task<T> OrAsync<T>(Task<T> call, T otherwise)
    {
        // A control that will not answer one question is still usable.
        try { return await call.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return otherwise; }
    }

    // ── Finding the window ─────────────────────────────────────────────

    private async Task<Node?> WindowNodeAsync(DesktopWindow window)
    {
        if (await ConnectAsync().ConfigureAwait(false) == null || window.ProcessId <= 0)
            return null;
        foreach (Node app in await ChildrenAsync(new Node(Registry, RootPath)).ConfigureAwait(false))
        {
            int process = await ProcessAsync(app.Bus).ConfigureAwait(false);
            if (process != window.ProcessId)
                continue;
            List<Node> frames = await OrAsync(ChildrenAsync(app), []).ConfigureAwait(false);
            Node? active = null, named = null;
            foreach (Node frame in frames)
            {
                if (window.Title.Length > 0 && await OrAsync(NameAsync(frame), "").ConfigureAwait(false) == window.Title)
                    named ??= frame;
                if ((await OrAsync(StatesAsync(frame), 0UL).ConfigureAwait(false) & 1UL << 1) != 0)
                    active ??= frame;
            }
            return named ?? active ?? (frames.Count == 1 ? frames[0] : null);
        }
        return null;
    }

    private async Task<int> ProcessAsync(string name)
        => ProcessOf?.Invoke(name) ?? (int)await OrAsync(CallAsync(_bus!, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetConnectionUnixProcessID",
            "s", (ref MessageWriter w) => w.WriteString(name), static (Message m, object? _) => m.GetBodyReader().ReadUInt32()), 0u).ConfigureAwait(false);

    /// <summary>Every window of every program that answers, asked at once. Null when there is no accessibility bus.</summary>
    public IReadOnlyList<TopLevel>? TopLevels() => TopLevels(false);

    public IReadOnlyList<TopLevel>? TopLevels(bool sizes)
    {
        try
        {
            return Wait(async () =>
            {
                if (await ConnectAsync().ConfigureAwait(false) == null)
                    return null;
                List<Node> apps = await ChildrenAsync(new Node(Registry, RootPath)).ConfigureAwait(false);
                IEnumerable<Task<IEnumerable<TopLevel>>> each = apps.Select(async app =>
                {
                    int process = await ProcessAsync(app.Bus).ConfigureAwait(false);
                    string name = await OrAsync(NameAsync(app), "").ConfigureAwait(false);
                    var frames = (await OrAsync(ChildrenAsync(app), []).ConfigureAwait(false)).Select(async frame =>
                    {
                        ulong states = await OrAsync(StatesAsync(frame), 0UL).ConfigureAwait(false);
                        return new TopLevel(frame.Bus + frame.Path, name, await OrAsync(NameAsync(frame), "").ConfigureAwait(false), process,
                            (states & 1UL << 1) != 0, (states & 1UL << 25) != 0)
                        {
                            Size = sizes && await OrAsync(ExtentsAsync(frame, 1), default).ConfigureAwait(false) is { Width: > 0, Height: > 0 } area ? (area.Width, area.Height) : default,
                        };
                    });
                    return (IEnumerable<TopLevel>)await Task.WhenAll(frames).ConfigureAwait(false);
                });
                return (IReadOnlyList<TopLevel>?)(await Task.WhenAll(each).ConfigureAwait(false)).SelectMany(found => found).ToList();
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>
    /// Whether anything showing inside this program has the keyboard. Null when that could not be found out in time,
    /// which the caller must not read as no.
    /// </summary>
    /// <param name="belowWindows">Count only what is inside its windows, not a window itself.</param>
    public bool? HasFocusInside(int process, bool belowWindows = false)
    {
        try
        {
            return Wait<bool?>(async () =>
            {
                if (await ConnectAsync().ConfigureAwait(false) == null)
                    return null;
                var level = new List<Node>();
                foreach (Node app in await ChildrenAsync(new Node(Registry, RootPath)).ConfigureAwait(false))
                {
                    if (await ProcessAsync(app.Bus).ConfigureAwait(false) == process)
                        level.Add(app);
                }
                var clock = Stopwatch.StartNew();
                // Depth 0 is the program, 1 its windows.
                for (int visited = 0, depth = 0; level.Count > 0; depth++)
                {
                    if (visited > MaxNodes || clock.Elapsed > Budget)
                        return null;
                    var next = await Task.WhenAll(level.Select(async node =>
                    {
                        // A part that does not answer fails the whole question: "unknown" must not turn into "no".
                        ulong states = await StatesAsync(node).ConfigureAwait(false);
                        bool showing = (states & 1UL << 25) != 0;
                        // Applications say nothing about showing; their windows do.
                        bool descend = showing || node.Path == RootPath;
                        return (Focused: showing && (states & 1UL << 12) != 0,
                            Children: descend ? await ChildrenAsync(node).ConfigureAwait(false) : []);
                    })).ConfigureAwait(false);
                    if ((!belowWindows || depth >= 2) && next.Any(found => found.Focused))
                        return true;
                    visited += level.Count;
                    level = next.SelectMany(found => found.Children).ToList();
                }
                return false;
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>
    /// What GNOME Shell (<paramref name="process"/>) draws, bottom to top, in screen coordinates. The shell keeps the windows
    /// of all programs in a "Window group" of its own tree, in stacking order. Null when the tree is not like that or did
    /// not answer in full: half an answer could leave out the very window that lies on top.
    /// </summary>
    public IReadOnlyList<StagePart>? Stage(int process)
    {
        const string Below = "Window group", Above = "Top window group";
        try
        {
            return Wait(async () =>
            {
                if (await ConnectAsync().ConfigureAwait(false) == null)
                    return null;
                async Task<(Node Node, string Name, bool Showing, Area Area)> Look(Node node)
                {
                    bool showing = (await StatesAsync(node).ConfigureAwait(false) & 1UL << 25) != 0;
                    // Hidden parts have no place; the shell answers with the smallest number there is.
                    return (node, await NameAsync(node).ConfigureAwait(false), showing, showing ? await ExtentsAsync(node).ConfigureAwait(false) : default);
                }
                async Task<(Node Node, string Name, bool Showing, Area Area)[]> Inside(Node node)
                    => await Task.WhenAll((await ChildrenAsync(node).ConfigureAwait(false)).Select(Look)).ConfigureAwait(false);

                var parts = new List<StagePart>();
                int visited = 0;
                async Task Shell((Node Node, string Name, bool Showing, Area Area) part, int depth)
                {
                    if (!part.Showing)
                        return;
                    if (++visited > MaxNodes)
                        throw new InvalidOperationException("The shell shows more parts than expected.");
                    if (part.Area is { Width: > 0, Height: > 0 })
                        parts.Add(new StagePart(StageKind.Shell, part.Area));
                    // A group without a size of its own can hold parts that have one.
                    else if (depth < 6)
                    {
                        foreach (var child in await Inside(part.Node).ConfigureAwait(false))
                            await Shell(child, depth + 1).ConfigureAwait(false);
                    }
                }

                foreach (Node app in await ChildrenAsync(new Node(Registry, RootPath)).ConfigureAwait(false))
                {
                    if (await ProcessAsync(app.Bus).ConfigureAwait(false) != process)
                        continue;
                    foreach (Node stage in await ChildrenAsync(app).ConfigureAwait(false))
                    {
                        bool found = false;
                        foreach (var layer in await Inside(stage).ConfigureAwait(false))
                        {
                            var groups = found ? [] : await Inside(layer.Node).ConfigureAwait(false);
                            if (found || groups.Count(group => group.Name == Below) != 1 || groups.Count(group => group.Name == Above) != 1)
                            {
                                await Shell(layer, 0).ConfigureAwait(false);
                                continue;
                            }
                            found = true;
                            foreach (var group in groups)
                            {
                                if (group.Name is not (Below or Above))
                                {
                                    await Shell(group, 0).ConfigureAwait(false);
                                    continue;
                                }
                                if (!group.Showing)
                                    continue;
                                foreach (var item in await Inside(group.Node).ConfigureAwait(false))
                                {
                                    if (item.Showing && item.Area is { Width: > 0, Height: > 0 })
                                        parts.Add(new StagePart(item.Name.EndsWith(" window", StringComparison.Ordinal) ? StageKind.Window
                                            : group.Name == Below && item.Name.Length == 0 ? StageKind.Background : StageKind.Shell, item.Area));
                                }
                            }
                        }
                        if (found)
                            return (IReadOnlyList<StagePart>?)parts;
                        parts.Clear();
                    }
                }
                return null;
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    // ── What the desktop asks for ──────────────────────────────────────

    /// <param name="shadow">X11: how far inside its window the program draws, because it draws its own shadow around it.</param>
    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window, Origin? origin = null, (int X, int Y) shadow = default)
    {
        try { return Wait(() => WalkAsync(window, origin, shadow)); }
        // Accessibility is optional: a screenshot-only turn must stay usable.
        catch (Exception ex) when (ex is not OutOfMemoryException) { return []; }
    }

    public FocusKind Focus(DesktopWindow window)
    {
        try
        {
            return Wait(async () =>
            {
                if (await WindowNodeAsync(window).ConfigureAwait(false) is not { } root)
                    return FocusKind.Unknown;
                var queue = new Queue<Node>([root]);
                var clock = Stopwatch.StartNew();
                for (int visited = 0; queue.Count > 0 && visited < MaxNodes && clock.Elapsed < Budget; visited++)
                {
                    Node node = queue.Dequeue();
                    ulong states = await OrAsync(StatesAsync(node), 0UL).ConfigureAwait(false);
                    if (visited > 0 && (states & 1UL << 25) == 0)
                        continue;
                    if ((states & 1UL << 12) != 0)
                    {
                        uint role = await OrAsync(RoleAsync(node), 0u).ConfigureAwait(false);
                        string name = await OrAsync(NameAsync(node), "").ConfigureAwait(false);
                        if (role == 40)
                            return FocusKind.Password;
                        if (role == 60 || name.StartsWith("Terminal input", StringComparison.OrdinalIgnoreCase))
                            return FocusKind.Terminal;
                        // A window or document says it has the focus before the control inside it does.
                        if (role is not (23 or 69 or 16 or 82 or 95 or 39 or 85))
                            return role == 0 ? FocusKind.Unknown : FocusKind.Normal;
                    }
                    foreach (Node child in await OrAsync(ChildrenAsync(node), []).ConfigureAwait(false))
                        queue.Enqueue(child);
                }
                return FocusKind.Unknown;
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return FocusKind.Unknown; }
    }

    private static string? RoleName(uint role) => role switch
    {
        43 or 62 or 129 => "Button",
        7 or 8 => "CheckBox",
        44 or 45 => "RadioButton",
        33 or 35 => "MenuItem",
        37 => "TabItem",
        32 => "ListItem",
        91 => "TreeItem",
        11 => "ComboBox",
        40 or 61 or 77 or 79 => "Edit",
        88 => "Hyperlink",
        39 or 99 => "Group",
        49 or 68 => "Pane",
        82 or >= 92 and <= 96 => "Document",
        6 or 18 => "Custom",
        27 => "Image",
        29 or 83 or 116 => "Text",
        _ => null,
    };

    private async Task<IReadOnlyList<ScreenControl>> WalkAsync(DesktopWindow window, Origin? origin, (int X, int Y) shadow)
    {
        if (await WindowNodeAsync(window).ConfigureAwait(false) is not { } root)
            return [];
        var controls = new List<ScreenControl>();
        // GTK 4 does not know where its windows are: it answers 0,0 for every control on the screen, and knows only their
        // places in the window, without its shadow.
        if (origin == null && root.Path.Contains("/a11y/", StringComparison.Ordinal) && !root.Path.StartsWith("/org/a11y/", StringComparison.Ordinal))
            origin = new Origin((window.Bounds.X + shadow.X, window.Bounds.Y + shadow.Y));
        Area frame = origin == null ? await OrAsync(ExtentsAsync(root), default).ConfigureAwait(false) : default;
        (int shiftX, int shiftY) = origin?.At ?? (frame is { X: 0, Y: 0, Width: > 0 } ? (window.Bounds.X, window.Bounds.Y) : (0, 0));
        var queue = new Queue<(Node Node, bool InDocument)>([(root, false)]);
        var clock = Stopwatch.StartNew();
        for (int visited = 0; queue.Count > 0 && visited < MaxNodes && clock.Elapsed < Budget; visited++)
        {
            (Node node, bool inDocument) = queue.Dequeue();
            ulong states = await OrAsync(StatesAsync(node), 0UL).ConfigureAwait(false);
            bool Has(int bit) => (states & 1UL << bit) != 0;
            uint role = await OrAsync(RoleAsync(node), 0u).ConfigureAwait(false);
            // What is not showing has no showing children, except tabs, which are counted even when scrolled away.
            if (visited > 0 && !Has(25) && role is not (37 or 38))
                continue;
            foreach (Node child in await OrAsync(ChildrenAsync(node), []).ConfigureAwait(false))
                queue.Enqueue((child, inDocument || RoleName(role) == "Document"));
            if (visited == 0 || RoleName(role) is not { } name)
                continue;

            string value = "", address = "";
            if (name == "Edit" && role != 40)
            {
                value = await OrAsync(TextAsync(node), "").ConfigureAwait(false);
            }
            if (name == "Document")
            {
                address = await OrAsync(OnAsync(node, "org.a11y.atspi.Document", "GetAttributeValue", static (Message m, object? _) => m.GetBodyReader().ReadString(), "s",
                    (ref MessageWriter w) => w.WriteString("DocURL")), "").ConfigureAwait(false);
            }
            Area bounds = origin is { At: null } ? default : await OrAsync(ExtentsAsync(node, origin == null ? 0u : 1u), default).ConfigureAwait(false);
            controls.Add(new ScreenControl(name, await OrAsync(NameAsync(node), "").ConfigureAwait(false), origin is { At: null } ? default : bounds with { X = bounds.X + shiftX, Y = bounds.Y + shiftY })
            {
                Value = value,
                Address = address,
                Enabled = Has(8) || Has(24),
                Showing = Has(25),
                Selected = name is "TabItem" or "ListItem" or "TreeItem" or "RadioButton" ? Has(23) || Has(4) : null,
                Checked = name == "CheckBox" || role == 62 ? Has(4) || Has(20) : null,
                Focused = Has(12),
                Editable = Has(7),
                Password = role == 40,
                InDocument = inDocument,
                Id = node.Bus + node.Path,
                Handle = node,
            });
        }
        return controls;
    }

    public bool Invoke(ScreenControl control)
    {
        if (control.Handle is not Node node || _bus == null)
            return false;
        try { return Wait(() => OnAsync(node, "org.a11y.atspi.Action", "DoAction", static (Message m, object? _) => m.GetBodyReader().ReadBool(), "i", (ref MessageWriter w) => w.WriteInt32(0))); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    private static readonly HashSet<string> PressActions = new(StringComparer.OrdinalIgnoreCase)
        { "click", "press", "activate", "toggle", "jump", "select", "switch", "check", "uncheck", "open" };

    private static List<string> ReadActions(Message m, object? _)
    {
        Reader reader = m.GetBodyReader();
        var names = new List<string>();
        ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            names.Add(reader.ReadString());
            reader.ReadString(); // What it does.
            reader.ReadString(); // Its keys.
        }
        return names;
    }

    private Task<bool> GrabFocusAsync(Node node) => OnAsync(node, "org.a11y.atspi.Component", "GrabFocus", static (Message m, object? _) => m.GetBodyReader().ReadBool());

    public bool FocusOn(ScreenControl control)
    {
        if (control.Handle is not Node node || _bus == null)
            return false;
        try { return Wait(() => GrabFocusAsync(node)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    /// <summary>
    /// Presses this control, or gives a text field the keyboard, as a click on it would. Name, kind and state are read
    /// again just before: a program may have put another control in its place. Returns null when done, otherwise why not.
    /// </summary>
    public string? Press(ScreenControl control)
    {
        const string Changed = "That control changed or is gone, so nothing was pressed. Look at the screen again.";
        if (control.Handle is not Node node || _bus == null)
            return Changed;
        bool sent = false;
        try
        {
            return Wait<string?>(async () =>
            {
                ulong states = await StatesAsync(node).ConfigureAwait(false);
                bool Has(int bit) => (states & 1UL << bit) != 0;
                if (!Has(25) || !(Has(8) || Has(24)) || RoleName(await RoleAsync(node).ConfigureAwait(false)) != control.Role
                    || await NameAsync(node).ConfigureAwait(false) != control.Name)
                    return Changed;
                List<string> actions = control.Role == "Edit" ? [] : await OrAsync(OnAsync(node, "org.a11y.atspi.Action", "GetActions", ReadActions), []).ConfigureAwait(false);
                int index = actions.FindIndex(PressActions.Contains);
                // Chromium names none of its actions; the first is what a click does.
                if (index < 0 && actions.Count > 0 && actions.All(name => name.Length == 0))
                    index = 0;
                if (index >= 0)
                {
                    sent = true;
                    return await OnAsync(node, "org.a11y.atspi.Action", "DoAction", static (Message m, object? _) => m.GetBodyReader().ReadBool(), "i",
                        (ref MessageWriter w) => w.WriteInt32(index)).ConfigureAwait(false) ? null : "The program refused to press that control. Use the keyboard.";
                }
                if (control.Role is "Edit" or "ComboBox" && await GrabFocusAsync(node).ConfigureAwait(false))
                    return null;
                return "That control cannot be pressed through the accessibility service. Use the keyboard (Tab, arrows, Enter, shortcuts).";
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return sent ? "The program did not say whether the control was pressed. Look at the screen before pressing it again." : Changed;
        }
    }

    public bool SetValue(ScreenControl control, string value)
    {
        if (control.Handle is not Node node || _bus == null || control.Password || !control.Editable)
            return false;
        try
        {
            return Wait(async () =>
            {
                if (!await OnAsync(node, "org.a11y.atspi.EditableText", "SetTextContents", static (Message m, object? _) => m.GetBodyReader().ReadBool(), "s",
                        (ref MessageWriter w) => w.WriteString(value)).ConfigureAwait(false))
                    return false;
                // Browsers report the new text a moment later.
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    string now = await TextAsync(node).ConfigureAwait(false);
                    if (now == value)
                        return true;
                    await Task.Delay(100).ConfigureAwait(false);
                }
                return false;
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }
}
