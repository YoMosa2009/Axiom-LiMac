using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>What this desktop's portals offer. A version of 0 means the interface is not there.</summary>
internal sealed record PortalSupport(uint RemoteDesktop, uint Devices, uint ScreenCast, uint Sources, uint CursorModes);

/// <summary>One shared screen: its PipeWire node and its place in the compositor's logical units, where the desktop says.</summary>
internal sealed record PortalStream(uint Node, (int X, int Y)? Position, (int Width, int Height)? Size);

/// <summary>The portal did not give what was asked. The message is for the user.</summary>
internal sealed class PortalException(string message) : Exception(message);

/// <summary>
/// One session of org.freedesktop.portal.RemoteDesktop with a ScreenCast selection: the user accepts it in the desktop's
/// own dialog, and input and pictures exist only while it is open.
/// https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.RemoteDesktop.html
/// </summary>
internal sealed class PortalSession : IAsyncDisposable
{
    public const uint Keyboard = 1, Pointer = 2;
    private const uint Monitor = 1, CursorHidden = 1, CursorEmbedded = 2;
    private const string Service = "org.freedesktop.portal.Desktop", Root = "/org/freedesktop/portal/desktop",
        RemoteDesktop = "org.freedesktop.portal.RemoteDesktop", ScreenCast = "org.freedesktop.portal.ScreenCast",
        RequestFace = "org.freedesktop.portal.Request", SessionFace = "org.freedesktop.portal.Session";

    private readonly DBusConnection _bus;
    private readonly string _portal;
    private readonly List<IDisposable> _watches = [];
    private string _session = "";
    private volatile bool _closed;

    public uint Devices { get; private set; }
    public IReadOnlyList<PortalStream> Streams { get; private set; } = [];
    /// <summary>For the next session, once; null unless asked for and given.</summary>
    public string? RestoreToken { get; private set; }
    public bool Open => !_closed && _session.Length > 0;
    /// <summary>What said that the desktop ended the session.</summary>
    public string? EndedBecause { get; private set; }

    /// <summary>Raised once, when the desktop, not Axiom, ends the session.</summary>
    public event Action? Closed;

    private PortalSession(DBusConnection bus, string portal) => (_bus, _portal) = (bus, portal);

    /// <summary>Connects and names Axiom to the portal; null when no portal runs.</summary>
    public static async Task<PortalSession?> ConnectAsync(string address, string? appId = null)
    {
        var bus = new DBusConnection(address);
        try
        {
            await bus.ConnectAsync().AsTask().WaitAsync(DBusCalls.Limit).ConfigureAwait(false);
            if (await DBusCalls.OwnerAsync(bus, Service).ConfigureAwait(false) is not { } portal)
            {
                bus.Dispose();
                return null;
            }
            var session = new PortalSession(bus, portal);
            if (appId != null)
            {
                // Lets the dialog name Axiom. Must come before any other portal call; older portals do not have it.
                try
                {
                    await DBusCalls.CallAsync(bus, Service, Root, "org.freedesktop.host.portal.Registry", "Register", "sa{sv}",
                        (ref MessageWriter w) => { w.WriteString(appId); w.WriteDictionary(new Dictionary<string, VariantValue>()); }).ConfigureAwait(false);
                }
                catch (DBusExceptionBase) { }
            }
            return session;
        }
        catch
        {
            bus.Dispose();
            throw;
        }
    }

    public async Task<PortalSupport> ProbeAsync()
    {
        async Task<uint> Read(string face, string name)
            => await DBusCalls.PropertyAsync(_bus, Service, Root, face, name).ConfigureAwait(false) is { Type: VariantValueType.UInt32 } value ? value.GetUInt32() : 0;

        uint remote = await Read(RemoteDesktop, "version").ConfigureAwait(false);
        uint cast = await Read(ScreenCast, "version").ConfigureAwait(false);
        return new PortalSupport(
            remote, remote > 0 ? await Read(RemoteDesktop, "AvailableDeviceTypes").ConfigureAwait(false) : 0,
            cast, cast > 0 ? await Read(ScreenCast, "AvailableSourceTypes").ConfigureAwait(false) : 0,
            cast > 1 ? await Read(ScreenCast, "AvailableCursorModes").ConfigureAwait(false) : 0);
    }

    /// <summary>
    /// Creates the session, says what is wanted, shows the desktop's dialog and waits for the user. Throws
    /// <see cref="PortalException"/> when refused.
    /// </summary>
    /// <param name="persist">Ask the desktop for a token that skips the dialog next time.</param>
    public async Task StartAsync(PortalSupport support, bool persist, string? restoreToken, CancellationToken token)
    {
        string sessionToken = Token();
        var created = await RequestAsync(RemoteDesktop, "CreateSession", "a{sv}", (ref MessageWriter w, Dictionary<string, VariantValue> options) =>
        {
            options["session_handle_token"] = sessionToken;
            w.WriteDictionary(options);
        }, token).ConfigureAwait(false);
        _session = created.TryGetValue("session_handle", out VariantValue handle)
            ? handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString()
            : throw new PortalException("The desktop's remote-control service did not open a session.");

        _watches.Add(await _bus.WatchSignalAsync(_portal, _session, SessionFace, "Closed", (Action<Notification>)(signal => { if (!signal.IsCompletion) Ended("the desktop closed the session"); }), ObserverFlags.None, false).ConfigureAwait(false));
        // Only the portal's own name: every other program coming and going would be traffic on this connection, see OpenPipeWireAsync.
        _watches.Add(await _bus.AddMatchAsync(new MatchRule
            {
                Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Path = "/org/freedesktop/DBus",
                Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = Service,
            },
            static (Message m, object? _) =>
            {
                Reader reader = m.GetBodyReader();
                return (Name: reader.ReadString(), Old: reader.ReadString(), New: reader.ReadString());
            },
            (Action<Notification<(string Name, string Old, string New)>>)(signal =>
            {
                if (signal.HasValue && signal.Value.Name == Service && signal.Value.New != _portal)
                    Ended("the portal service went away");
            }), emitOnCapturedContext: false).ConfigureAwait(false));
        _ = _bus.DisconnectedAsync().ContinueWith(lost => Ended("the D-Bus connection dropped: " + lost.Result?.Message), TaskScheduler.Default);

        await RequestAsync(RemoteDesktop, "SelectDevices", "oa{sv}", (ref MessageWriter w, Dictionary<string, VariantValue> options) =>
        {
            w.WriteObjectPath(_session);
            options["types"] = support.Devices & (Keyboard | Pointer);
            if (persist && support.RemoteDesktop >= 2)
            {
                options["persist_mode"] = 2u;
                if (!string.IsNullOrEmpty(restoreToken))
                    options["restore_token"] = restoreToken;
            }
            w.WriteDictionary(options);
        }, token).ConfigureAwait(false);

        // A remote desktop session persists only through RemoteDesktop: ScreenCast refuses persist options here.
        await RequestAsync(ScreenCast, "SelectSources", "oa{sv}", (ref MessageWriter w, Dictionary<string, VariantValue> options) =>
        {
            w.WriteObjectPath(_session);
            options["types"] = Monitor;
            options["multiple"] = true;
            if ((support.CursorModes & CursorHidden) != 0)
                options["cursor_mode"] = CursorHidden;
            else if ((support.CursorModes & CursorEmbedded) != 0)
                options["cursor_mode"] = CursorEmbedded;
            w.WriteDictionary(options);
        }, token).ConfigureAwait(false);

        var started = await RequestAsync(RemoteDesktop, "Start", "osa{sv}", (ref MessageWriter w, Dictionary<string, VariantValue> options) =>
        {
            w.WriteObjectPath(_session);
            w.WriteString(""); // No parent window: Axiom draws through XWayland, whose ids the portal cannot use reliably.
            w.WriteDictionary(options);
        }, token).ConfigureAwait(false);

        Devices = started.TryGetValue("devices", out VariantValue devices) ? devices.GetUInt32() : 0;
        RestoreToken = started.TryGetValue("restore_token", out VariantValue restore) ? restore.GetString() : null;
        Streams = started.TryGetValue("streams", out VariantValue streams) ? ReadStreams(streams) : [];
        if (Streams.Count == 0)
            throw new PortalException("No screen was shared, so nothing was captured or sent.");

        if (_closed)
            throw new PortalException("The desktop ended the sharing before it began.");
    }

    /// <summary>A new PipeWire connection that sees only the shared screens. Whoever takes it owns it; one per stream.</summary>
    public async Task<SafeFileHandle> OpenPipeWireAsync()
    {
        // Tmds.DBus.Protocol 0.94.1 drops the file descriptor, and with it the whole connection and the session, when
        // another message is read from the socket together with the one that carries it ("Received less handles than
        // UNIX_FDS"). The bus answers in order, so after this round trip no answer to an earlier call is still on its way.
        await DBusCalls.CallAsync(_bus, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus.Peer", "Ping").ConfigureAwait(false);
        return await DBusCalls.CallAsync(_bus, Service, Root, ScreenCast, "OpenPipeWireRemote", "oa{sv}",
            (ref MessageWriter w) => { w.WriteObjectPath(_session); w.WriteDictionary(new Dictionary<string, VariantValue>()); },
            static (Message m, object? _) => m.GetBodyReader().ReadHandle<SafeFileHandle>()!).ConfigureAwait(false);
    }

    private static List<PortalStream> ReadStreams(VariantValue streams)
    {
        var result = new List<PortalStream>();
        for (int i = 0; i < streams.Count; i++)
        {
            VariantValue stream = streams.GetItem(i);
            Dictionary<string, VariantValue> properties = stream.GetItem(1).GetDictionary<string, VariantValue>();
            (int, int)? Pair(string name) => properties.TryGetValue(name, out VariantValue pair) && pair.Count == 2
                ? (pair.GetItem(0).GetInt32(), pair.GetItem(1).GetInt32()) : null;
            result.Add(new PortalStream(stream.GetItem(0).GetUInt32(), Pair("position"), Pair("size")));
        }
        return result;
    }

    // ── Requests ───────────────────────────────────────────────────────

    private delegate void Arguments(ref MessageWriter writer, Dictionary<string, VariantValue> options);

    private static string Token() => "axiom" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));

    /// <summary>A portal request: the answer is a Response signal on a path known before the call, so none is missed.</summary>
    private async Task<Dictionary<string, VariantValue>> RequestAsync(string face, string member, string signature, Arguments arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string handle = Token();
        string path = $"{Root}/request/{_bus.UniqueName!.TrimStart(':').Replace('.', '_')}/{handle}";
        var answer = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable watch = await _bus.WatchSignalAsync(_portal, path, RequestFace, "Response",
            static (Message m, object? _) =>
            {
                Reader reader = m.GetBodyReader();
                return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
            },
            (Action<Notification<(uint, Dictionary<string, VariantValue>)>>)(signal =>
            {
                if (signal.HasValue)
                    answer.TrySetResult(signal.Value);
            }), ObserverFlags.None, false).ConfigureAwait(false);

        Action ended = () => answer.TrySetException(new PortalException("The desktop ended the session while asking."));
        Closed += ended;
        try
        {
            try
            {
                await DBusCalls.CallAsync(_bus, Service, Root, face, member, signature, (ref MessageWriter w) =>
                    arguments(ref w, new Dictionary<string, VariantValue> { ["handle_token"] = handle })).ConfigureAwait(false);
            }
            catch (DBusExceptionBase ex)
            {
                throw new PortalException($"The desktop did not accept {member}: {ex.Message}");
            }
            if (_closed)
                ended();

            uint code;
            Dictionary<string, VariantValue> results;
            try
            {
                (code, results) = await answer.Task.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Takes the dialog off the screen.
                try { await DBusCalls.CallAsync(_bus, Service, path, RequestFace, "Close").ConfigureAwait(false); }
                catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException) { }
                throw;
            }
            return code switch
            {
                0 => results,
                1 => throw new PortalException("You declined the screen sharing and remote control request, so nothing was captured or sent."),
                _ => throw new PortalException("The desktop ended the screen sharing and remote control request without granting it."),
            };
        }
        finally
        {
            Closed -= ended;
        }
    }

    private void Ended(string why)
    {
        lock (_watches)
        {
            if (_closed)
                return;
            _closed = true;
            EndedBecause = why;
        }
        Closed?.Invoke();
    }

    // ── Input ──────────────────────────────────────────────────────────

    private async Task<bool> NotifyAsync(string member, string signature, DBusCalls.Body body)
    {
        if (!Open)
            return false;
        try
        {
            await DBusCalls.CallAsync(_bus, Service, Root, RemoteDesktop, member, signature, (ref MessageWriter w) =>
            {
                w.WriteObjectPath(_session);
                w.WriteDictionary(new Dictionary<string, VariantValue>());
                body(ref w);
            }).ConfigureAwait(false);
            return !_closed;
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException)
        {
            return false;
        }
    }

    public Task<bool> MoveAsync(uint node, double x, double y)
        => NotifyAsync("NotifyPointerMotionAbsolute", "oa{sv}udd", (ref MessageWriter w) => { w.WriteUInt32(node); w.WriteDouble(x); w.WriteDouble(y); });

    /// <param name="button">A Linux input event code.</param>
    public Task<bool> ButtonAsync(int button, bool down)
        => NotifyAsync("NotifyPointerButton", "oa{sv}iu", (ref MessageWriter w) => { w.WriteInt32(button); w.WriteUInt32(down ? 1u : 0u); });

    /// <param name="axis">0 up and down, 1 left and right; steps above 0 go down or right.</param>
    public Task<bool> AxisAsync(uint axis, int steps)
        => NotifyAsync("NotifyPointerAxisDiscrete", "oa{sv}ui", (ref MessageWriter w) => { w.WriteUInt32(axis); w.WriteInt32(steps); });

    public Task<bool> KeysymAsync(int keysym, bool down)
        => NotifyAsync("NotifyKeyboardKeysym", "oa{sv}iu", (ref MessageWriter w) => { w.WriteInt32(keysym); w.WriteUInt32(down ? 1u : 0u); });

    public async ValueTask DisposeAsync()
    {
        bool open;
        lock (_watches)
        {
            open = !_closed && _session.Length > 0;
            _closed = true;
        }
        if (open)
        {
            try { await DBusCalls.CallAsync(_bus, Service, _session, SessionFace, "Close").ConfigureAwait(false); }
            catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException) { }
        }
        foreach (IDisposable watch in _watches)
            watch.Dispose();
        _bus.Dispose();
    }
}
