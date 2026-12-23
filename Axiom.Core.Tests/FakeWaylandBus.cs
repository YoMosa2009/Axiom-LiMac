using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Axiom.Core.ComputerUse;
using Axiom.Core.ComputerUse.Wayland;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

/// <summary>A dbus-daemon of its own, so that no test touches the desktop's real bus.</summary>
internal sealed class PrivateBus : IDisposable
{
    private readonly Process _daemon;
    public string Address { get; }

    private PrivateBus(Process daemon, string address) => (_daemon, Address) = (daemon, address);

    public static PrivateBus? Start()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/dbus-daemon"))
            return null;
        var start = new ProcessStartInfo("/usr/bin/dbus-daemon") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "--session", "--nofork", "--print-address=1" })
            start.ArgumentList.Add(argument);
        Process daemon = Process.Start(start)!;
        string? address = daemon.StandardOutput.ReadLine();
        _ = daemon.StandardError.ReadToEndAsync();
        return string.IsNullOrEmpty(address) ? null : new PrivateBus(daemon, address);
    }

    // Off the test's thread: the fake services must answer while that thread waits, as a real service would.
    public DBusConnection Connect(string? name, IPathMethodHandler handler) => Task.Run(async () =>
    {
        var connection = new DBusConnection(Address);
        await connection.ConnectAsync();
        connection.AddMethodHandler(handler);
        if (name != null)
            await connection.RequestNameAsync(name, RequestNameOptions.Default);
        return connection;
    }).GetAwaiter().GetResult();

    public void Dispose()
    {
        _daemon.Kill();
        _daemon.WaitForExit(5000);
        _daemon.Dispose();
    }
}

/// <summary>One object tree of a fake service.</summary>
internal sealed class Handler(string path, Action<MethodContext> handle) : IPathMethodHandler
{
    public string Path => path;
    public bool HandlesChildPaths => true;

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        handle(context);
        return default;
    }

    public static void Reply(MethodContext context, string? signature = null, DBusCalls.Body? body = null)
    {
        MessageWriter writer = context.CreateReplyWriter(signature);
        try
        {
            body?.Invoke(ref writer);
            context.Reply(writer.CreateMessage());
        }
        finally
        {
            writer.Dispose();
        }
    }
}

/// <summary>org.freedesktop.portal.Desktop as far as Axiom uses it. Records every call.</summary>
internal sealed class FakePortal : IDisposable
{
    private readonly DBusConnection _bus;
    private string _session = "", _client = "";

    public List<string> Calls { get; } = [];
    public Dictionary<string, Dictionary<string, VariantValue>> Options { get; } = [];
    public string Session => _session;
    public uint RemoteDesktop { get; set; } = 2;
    public uint ScreenCast { get; set; } = 5;
    public uint Available { get; set; } = 3;
    public uint Granted { get; set; } = 3;
    /// <summary>What the user answers: 0 accept, 1 decline; null leaves the dialog open.</summary>
    public uint? Answer { get; set; } = 0;
    public string? Token { get; set; }
    /// <summary>GNOME's focus-mode; null for a portal without settings.</summary>
    public string? FocusMode { get; set; }
    public Action? Moved { get; set; }
    public (uint Node, int X, int Y, int Width, int Height)[] Streams { get; set; } = [(42, 0, 0, 800, 600)];

    public FakePortal(PrivateBus bus)
    {
        _bus = bus.Connect("org.freedesktop.portal.Desktop", new Handler("/org/freedesktop/portal/desktop", Handle));
    }

    public List<string> Sent { get { lock (Calls) return Calls.Where(call => call.StartsWith("Notify", StringComparison.Ordinal)).ToList(); } }
    public List<string> All { get { lock (Calls) return Calls.ToList(); } }

    private void Note(string call)
    {
        lock (Calls)
            Calls.Add(call);
    }

    private void Handle(MethodContext context)
    {
        Message request = context.Request;
        string member = request.MemberAsString!;
        Reader reader = request.GetBodyReader();
        if (request.InterfaceAsString == "org.freedesktop.DBus.Properties" && member == "Get")
        {
            string face = reader.ReadString(), name = reader.ReadString();
            bool remote = face.EndsWith("RemoteDesktop", StringComparison.Ordinal);
            uint value = name switch
            {
                "version" => remote ? RemoteDesktop : ScreenCast,
                "AvailableDeviceTypes" => Available,
                "AvailableSourceTypes" => 3,
                _ => 3,
            };
            if (value == 0 && name == "version")
                context.ReplyError("org.freedesktop.DBus.Error.UnknownInterface", "No such interface");
            else
                Handler.Reply(context, "v", (ref MessageWriter w) => w.WriteVariantUInt32(value));
            return;
        }
        if (request.InterfaceAsString == "org.freedesktop.host.portal.Registry")
        {
            Note("Register " + reader.ReadString());
            Handler.Reply(context);
            return;
        }

        _client = request.SenderAsString!;
        switch (member)
        {
            case "CreateSession":
                {
                    Dictionary<string, VariantValue> options = reader.ReadDictionaryOfStringToVariantValue();
                    _session = $"/org/freedesktop/portal/desktop/session/{Sender}/{options["session_handle_token"].GetString()}";
                    Request(context, member, options, 0, new() { ["session_handle"] = _session });
                    break;
                }
            case "SelectDevices" or "SelectSources":
                {
                    reader.ReadObjectPath();
                    Request(context, member, reader.ReadDictionaryOfStringToVariantValue(), 0, []);
                    break;
                }
            case "Start":
                {
                    reader.ReadObjectPath();
                    reader.ReadString();
                    Request(context, member, reader.ReadDictionaryOfStringToVariantValue(), Answer, null);
                    break;
                }
            case "OpenPipeWireRemote":
                {
                    Note(member);
                    SafeFileHandle handle = File.OpenHandle("/dev/null"); // The message takes it over.
                    Handler.Reply(context, "h", (ref MessageWriter w) => w.WriteHandle(handle));
                    break;
                }
            case "ReadOne": // The Settings portal.
                if (FocusMode is { } mode && reader.ReadString() == "org.gnome.desktop.wm.preferences")
                    Handler.Reply(context, "v", (ref MessageWriter w) => w.WriteVariantString(mode));
                else
                    context.ReplyUnknownMethodError();
                break;
            case "Close":
                Note(request.InterfaceAsString!.EndsWith("Request", StringComparison.Ordinal) ? "Request.Close" : "Session.Close");
                Handler.Reply(context);
                break;
            default:
                {
                    reader.ReadObjectPath();
                    reader.ReadDictionaryOfStringToVariantValue();
                    Note(member + " " + member switch
                    {
                        "NotifyPointerMotionAbsolute" => $"{reader.ReadUInt32()} {reader.ReadDouble()} {reader.ReadDouble()}",
                        "NotifyPointerButton" => $"{reader.ReadInt32()} {reader.ReadUInt32()}",
                        "NotifyPointerAxisDiscrete" => $"{reader.ReadUInt32()} {reader.ReadInt32()}",
                        _ => $"{reader.ReadInt32()} {reader.ReadUInt32()}",
                    });
                    if (member == "NotifyPointerMotionAbsolute")
                        Moved?.Invoke();
                    Handler.Reply(context);
                    break;
                }
        }
    }

    private string Sender => _client.TrimStart(':').Replace('.', '_');

    private void Request(MethodContext context, string member, Dictionary<string, VariantValue> options, uint? code, Dictionary<string, VariantValue>? results)
    {
        Note(member);
        lock (Calls)
            Options[member] = options;
        string path = $"/org/freedesktop/portal/desktop/request/{Sender}/{options["handle_token"].GetString()}";
        Handler.Reply(context, "o", (ref MessageWriter w) => w.WriteObjectPath(path));
        if (code is not { } answer)
            return;
        // One variable only: a copy of the writer would hand its buffer back to the shared pool while it is being sent.
        MessageWriter writer = _bus.GetMessageWriter();
        writer.WriteSignalHeader(_client, path, "org.freedesktop.portal.Request", "Response", "ua{sv}");
        writer.WriteUInt32(answer);
        if (results != null || answer != 0)
            writer.WriteDictionary(results ?? []);
        else
            WriteStartResults(ref writer);
        _bus.TrySendMessage(writer.CreateMessage());
    }

    private void WriteStartResults(ref MessageWriter writer)
    {
        ArrayStart all = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("devices");
        writer.WriteVariantUInt32(Granted);
        if (Token != null)
        {
            writer.WriteDictionaryEntryStart();
            writer.WriteString("restore_token");
            writer.WriteVariantString(Token);
        }
        writer.WriteDictionaryEntryStart();
        writer.WriteString("streams");
        writer.WriteSignature("a(ua{sv})");
        ArrayStart streams = writer.WriteArrayStart(DBusType.Struct);
        foreach (var stream in Streams)
        {
            writer.WriteStructureStart();
            writer.WriteUInt32(stream.Node);
            ArrayStart properties = writer.WriteDictionaryStart();
            foreach ((string name, int first, int second) in new[] { ("position", stream.X, stream.Y), ("size", stream.Width, stream.Height) })
            {
                writer.WriteDictionaryEntryStart();
                writer.WriteString(name);
                writer.WriteSignature("(ii)");
                writer.WriteStructureStart();
                writer.WriteInt32(first);
                writer.WriteInt32(second);
            }
            writer.WriteDictionaryEnd(properties);
        }
        writer.WriteArrayEnd(streams);
        writer.WriteDictionaryEnd(all);
    }

    /// <summary>The user ends the sharing from the desktop's own indicator.</summary>
    public void EndSharing(string? session = null)
    {
        // One variable only: a copy of the writer would hand its buffer back to the shared pool while it is being sent.
        MessageWriter writer = _bus.GetMessageWriter();
        writer.WriteSignalHeader(_client, session ?? _session, "org.freedesktop.portal.Session", "Closed", "a{sv}");
        writer.WriteDictionary(new Dictionary<string, VariantValue>());
        _bus.TrySendMessage(writer.CreateMessage());
    }

    public void Dispose() => _bus.Dispose();
}

/// <summary>The accessibility bus: programs, their windows, and what has the keyboard inside them.</summary>
internal sealed class FakeAccessibility : IDisposable
{
    public sealed class Node(string name, uint role = 0, ulong states = 0)
    {
        public string Name { get; set; } = name;
        public uint Role { get; set; } = role;
        public ulong States { get; set; } = states;
        public List<Node> Children { get; } = [];
        public string[] Actions { get; set; } = [];
        public Area Place { get; set; }
        /// <summary>Like Chromium's: answers with an empty place for each child until somebody asks for the relations.</summary>
        public bool Asleep { get; set; }
        /// <summary>What was done to it: the name of an action, or "focus".</summary>
        public List<string> Done { get; } = [];
    }

    public const ulong Sensitive = 1UL << 24, Active = 1UL << 1, Focused = 1UL << 12, Showing = 1UL << 25;
    private const string Root = "/org/a11y/atspi/accessible/root", Base = "/org/a11y/atspi/accessible/";

    // One connection owns the registry and a name per program: the message's destination says which program is meant.
    private readonly DBusConnection _bus;
    private readonly List<(string Name, Node App, int Process)> _apps = [];
    private readonly List<Node> _nodes = [];

    /// <summary>The desktop's "a program reads the screen's controls".</summary>
    public bool SwitchedOn { get; set; }

    public FakeAccessibility(PrivateBus bus)
    {
        _bus = bus.Connect("org.a11y.Bus", new Handler("/org/a11y", context =>
        {
            if (context.Request.PathAsString == "/org/a11y/bus" && context.Request.MemberAsString == "Get")
            {
                Reader asked = context.Request.GetBodyReader();
                asked.ReadString();
                if (asked.ReadString() == "IsEnabled")
                    Handler.Reply(context, "v", (ref MessageWriter w) => w.WriteVariantBool(SwitchedOn));
                else
                    context.ReplyUnknownMethodError();
            }
            else if (context.Request.PathAsString == "/org/a11y/bus" && context.Request.MemberAsString == "Set")
            {
                Reader given = context.Request.GetBodyReader();
                given.ReadString();
                given.ReadString();
                SwitchedOn = given.ReadVariantValue().GetBool();
                Handler.Reply(context);
            }
            else if (context.Request.PathAsString == "/org/a11y/bus")
                Handler.Reply(context, "s", (ref MessageWriter w) => w.WriteString(bus.Address));
            else
                Handle(context);
        }));
        Own("org.a11y.atspi.Registry");
    }

    private void Own(string name) => Task.Run(() => _bus.RequestNameAsync(name, RequestNameOptions.Default)).GetAwaiter().GetResult();

    /// <summary>A program with one window.</summary>
    public (Node Window, Node Field) Add(string program, int process, string title, bool active, uint fieldRole = 79)
    {
        var field = new Node("", fieldRole, Showing | (active ? Focused : 0));
        var window = new Node(title, 23, Showing | (active ? Active : 0)) { Children = { field } };
        var app = new Node(program, 75) { Children = { window } };
        string name;
        lock (_apps)
        {
            name = "test.a11y.App" + _apps.Count;
            _apps.Add((name, app, process));
        }
        Own(name);
        return (window, field);
    }

    public int ProcessOf(string name)
    {
        lock (_apps)
            return _apps.FirstOrDefault(app => app.Name == name).Process;
    }

    private void Handle(MethodContext context)
    {
        string name = context.Request.DestinationAsString!;
        (string Name, Node App, int Process)[] apps;
        lock (_apps)
            apps = _apps.ToArray();
        if (name == "org.a11y.atspi.Registry")
        {
            Handler.Reply(context, "a(so)", (ref MessageWriter w) =>
            {
                ArrayStart array = w.WriteArrayStart(DBusType.Struct);
                foreach (var found in apps)
                {
                    w.WriteStructureStart();
                    w.WriteString(found.Name);
                    w.WriteObjectPath(Root);
                }
                w.WriteArrayEnd(array);
            });
            return;
        }
        Node app = apps.First(found => found.Name == name).App;
        string path = context.Request.PathAsString!;
        Node node;
        lock (_nodes)
            node = path == Root ? app : _nodes[int.Parse(path[Base.Length..])];
        switch (context.Request.MemberAsString)
        {
            case "GetChildren":
                Handler.Reply(context, "a(so)", (ref MessageWriter w) =>
                {
                    ArrayStart array = w.WriteArrayStart(DBusType.Struct);
                    foreach (Node child in node.Children)
                    {
                        int index;
                        lock (_nodes)
                        {
                            index = _nodes.IndexOf(child);
                            if (index < 0)
                            {
                                index = _nodes.Count;
                                _nodes.Add(child);
                            }
                        }
                        w.WriteStructureStart();
                        w.WriteString(name);
                        w.WriteObjectPath(node.Asleep ? "/org/a11y/atspi/null" : Base + index);
                    }
                    w.WriteArrayEnd(array);
                });
                break;
            case "GetState":
                Handler.Reply(context, "au", (ref MessageWriter w) => w.WriteArray(new[] { (uint)node.States, (uint)(node.States >> 32) }));
                break;
            case "GetRelationSet":
                node.Asleep = false;
                Handler.Reply(context, "a(ua(so))", (ref MessageWriter w) => w.WriteArrayEnd(w.WriteArrayStart(DBusType.Struct)));
                break;
            case "GetRole":
                Handler.Reply(context, "u", (ref MessageWriter w) => w.WriteUInt32(node.Role));
                break;
            case "Get":
                Handler.Reply(context, "v", (ref MessageWriter w) => w.WriteVariantString(node.Name));
                break;
            case "GetActions":
                Handler.Reply(context, "a(sss)", (ref MessageWriter w) =>
                {
                    ArrayStart array = w.WriteArrayStart(DBusType.Struct);
                    foreach (string action in node.Actions)
                    {
                        w.WriteStructureStart();
                        w.WriteString(action);
                        w.WriteString("");
                        w.WriteString("");
                    }
                    w.WriteArrayEnd(array);
                });
                break;
            case "GetExtents":
                Handler.Reply(context, "(iiii)", (ref MessageWriter w) =>
                {
                    w.WriteStructureStart();
                    foreach (int number in new[] { node.Place.X, node.Place.Y, node.Place.Width, node.Place.Height })
                        w.WriteInt32(number);
                });
                break;
            case "DoAction":
                node.Done.Add(node.Actions[context.Request.GetBodyReader().ReadInt32()]);
                Handler.Reply(context, "b", (ref MessageWriter w) => w.WriteBool(true));
                break;
            case "GrabFocus":
                node.Done.Add("focus");
                Handler.Reply(context, "b", (ref MessageWriter w) => w.WriteBool(true));
                break;
            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }

    public void Dispose() => _bus.Dispose();
}

/// <summary>org.gnome.Shell as far as Axiom asks it: whether the overview is open.</summary>
internal sealed class FakeGnomeShell : IDisposable
{
    private readonly DBusConnection _bus;
    public bool OverviewActive { get; set; }
    /// <summary>The overview does not close when asked to.</summary>
    public bool Stuck { get; set; }

    public FakeGnomeShell(PrivateBus bus)
        => _bus = bus.Connect("org.gnome.Shell", new Handler("/org/gnome/Shell", context
            =>
        {
            if (context.Request.MemberAsString == "Set")
            {
                Reader given = context.Request.GetBodyReader();
                given.ReadString();
                given.ReadString();
                OverviewActive = given.ReadVariantValue().GetBool() || Stuck;
                Handler.Reply(context);
            }
            else
                Handler.Reply(context, "v", (ref MessageWriter w) => w.WriteVariantBool(OverviewActive));
        }));

    public void Dispose() => _bus.Dispose();
}

/// <summary>KWin's scripting interface: it "runs" the script by answering with the windows given here.</summary>
internal sealed class FakeKWin : IDisposable
{
    public sealed record Window(string Id, int Pid, string Class, string Title, int X, int Y, int Width, int Height, bool Active);

    private readonly DBusConnection _bus;
    private string _script = "";

    /// <summary>Bottom to top.</summary>
    public List<Window> Windows { get; } = [];
    public List<string> Scripts { get; } = [];

    public FakeKWin(PrivateBus bus)
    {
        _bus = bus.Connect("org.kde.KWin", new Handler("/Scripting", context =>
        {
            switch (context.Request.MemberAsString)
            {
                case "loadScript":
                    _script = File.ReadAllText(context.Request.GetBodyReader().ReadString());
                    lock (Scripts)
                        Scripts.Add(_script);
                    Handler.Reply(context, "i", (ref MessageWriter w) => w.WriteInt32(0));
                    break;
                case "run":
                    Handler.Reply(context);
                    Answer();
                    break;
                default:
                    Handler.Reply(context, "b", (ref MessageWriter w) => w.WriteBool(true));
                    break;
            }
        }));
    }

    private void Answer()
    {
        Match call = Regex.Match(_script, "callDBus\\(\"([^\"]+)\", \"([^\"]+)\", \"([^\"]+)\", \"Windows\", \"([^\"]+)\"");
        string wanted = Regex.Match(_script, "var wanted = \"([^\"]*)\"").Groups[1].Value;
        Window[] windows;
        lock (Windows)
        {
            if (Windows.FindIndex(w => w.Id == wanted) is var at && at >= 0)
            {
                Window raised = Windows[at] with { Active = true };
                Windows.RemoveAt(at);
                for (int i = 0; i < Windows.Count; i++)
                    Windows[i] = Windows[i] with { Active = false };
                Windows.Add(raised);
            }
            windows = Windows.ToArray();
        }
        string json = JsonSerializer.Serialize(windows.Select(w => new
        {
            id = w.Id, pid = w.Pid, cls = w.Class, name = w.Class, title = w.Title, x = w.X, y = w.Y, w = w.Width, h = w.Height,
            cx = w.X, cy = w.Y, hidden = false, active = w.Active, plain = true, desktop = false,
        }));
        MessageWriter message = _bus.GetMessageWriter();
        message.WriteMethodCallHeader(call.Groups[1].Value, call.Groups[2].Value, call.Groups[3].Value, "Windows", "ss");
        message.WriteString(call.Groups[4].Value);
        message.WriteString(json);
        _bus.TrySendMessage(message.CreateMessage());
    }

    public void Dispose() => _bus.Dispose();
}

internal sealed class FakeFrames(int width, int height) : IFrameSource
{
    public long Count => 1;
    public bool Disposed { get; private set; }
    public Picture? Latest() => new(width, height, new byte[width * height * 4]);
    public void Dispose() => Disposed = true;
}
