using System.Security.Cryptography;
using System.Text.Json;
using Axiom.Core.ComputerUse.X11;
using Tmds.DBus.Protocol;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>
/// KDE Plasma 6: KWin tells a script which windows there are, in stacking order and with positions. Axiom loads a small
/// script over D-Bus, the script calls back once, and the script is removed again. KWin's scripting interface and
/// objects: https://develop.kde.org/docs/plasma/kwin/api/
/// </summary>
internal sealed class KWinWindows : IWaylandWindows, IPathMethodHandler
{
    private const string Service = "org.kde.KWin", Face = "work.axiominference.axiom.KWin", ObjectPathName = "/work/axiominference/axiom/KWin";
    private static readonly TimeSpan Answer = TimeSpan.FromSeconds(2);

    private readonly DBusConnection _bus;
    private readonly AtSpi _atSpi;
    private readonly Func<bool> _locked;
    private readonly string _folder, _kwin;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Dictionary<string, nint> _ids = [];
    private readonly Dictionary<nint, (string Uuid, (int X, int Y) Client)> _known = [];
    private (string Nonce, TaskCompletionSource<string> Text)? _waiting;

    private KWinWindows(DBusConnection bus, string kwin, AtSpi atSpi, Func<bool> locked, string folder)
        => (_bus, _kwin, _atSpi, _locked, _folder) = (bus, kwin, atSpi, locked, folder);

    /// <summary>Null when this is not a KWin whose scripts answer.</summary>
    public static async Task<KWinWindows?> OpenAsync(DBusConnection bus, AtSpi atSpi, Func<bool> locked, string folder)
    {
        if (await DBusCalls.OwnerAsync(bus, Service).ConfigureAwait(false) is not { } kwin)
            return null;
        var windows = new KWinWindows(bus, kwin, atSpi, locked, folder);
        bus.AddMethodHandler(windows);
        if (await windows.ReadAsync().ConfigureAwait(false) != null)
            return windows;
        windows.Dispose();
        return null;
    }

    public string Path => ObjectPathName;
    public bool HandlesChildPaths => false;

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        Message request = context.Request;
        // Only KWin itself, answering the question just asked: any program on the session bus can call this.
        if (request.SenderAsString == _kwin && request.InterfaceAsString == Face && request.MemberAsString == "Windows"
            && request.SignatureAsString == "ss" && _waiting is { } waiting)
        {
            Reader reader = request.GetBodyReader();
            string nonce = reader.ReadString(), text = reader.ReadString();
            if (nonce == waiting.Nonce)
                waiting.Text.TrySetResult(text);
            using MessageWriter reply = context.CreateReplyWriter(null);
            context.Reply(reply.CreateMessage());
        }
        else
            context.ReplyUnknownMethodError();
        return default;
    }

    internal static string Script(string service, string nonce, string? activate) => $$"""
        var all = workspace.stackingOrder;
        var wanted = "{{activate}}";
        var out = [];
        if (all) {
            for (var i = 0; i < all.length; ++i) {
                var w = all[i];
                if (wanted !== "" && String(w.internalId) === wanted) { w.minimized = false; workspace.activeWindow = w; }
            }
            all = workspace.stackingOrder;
            for (var i = 0; i < all.length; ++i) {
                var w = all[i], g = w.frameGeometry, c = w.clientGeometry;
                var desktops = w.desktops, here = !desktops || desktops.length === 0;
                for (var d = 0; !here && d < desktops.length; ++d) here = desktops[d] === workspace.currentDesktop;
                out.push({ id: String(w.internalId), pid: w.pid, cls: String(w.resourceClass), name: String(w.resourceName),
                    title: String(w.caption), x: g.x, y: g.y, w: g.width, h: g.height, cx: c.x, cy: c.y,
                    hidden: !!(w.minimized || w.hidden || !here), active: w === workspace.activeWindow,
                    plain: !!(w.normalWindow || w.dialog), desktop: !!w.desktopWindow });
            }
        }
        callDBus("{{service}}", "{{ObjectPathName}}", "{{Face}}", "Windows", "{{nonce}}", all ? JSON.stringify(out) : "old");
        """;

    private async Task<List<JsonElement>?> ReadAsync(string? activate = null)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        string plugin = "axiom-windows-" + nonce;
        string file = System.IO.Path.Combine(_folder, plugin + ".js");
        try
        {
            var text = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting = (nonce, text);
            Directory.CreateDirectory(_folder);
            await File.WriteAllTextAsync(file, Script(_bus.UniqueName!, nonce, activate)).ConfigureAwait(false);
            int id = await DBusCalls.CallAsync(_bus, Service, "/Scripting", "org.kde.kwin.Scripting", "loadScript", "ss",
                (ref MessageWriter w) => { w.WriteString(file); w.WriteString(plugin); }, static (Message m, object? _) => m.GetBodyReader().ReadInt32()).ConfigureAwait(false);
            if (id < 0)
                return null;
            try
            {
                await DBusCalls.CallAsync(_bus, Service, "/Scripting/Script" + id, "org.kde.kwin.Script", "run").ConfigureAwait(false);
                string answer = await text.Task.WaitAsync(Answer).ConfigureAwait(false);
                if (answer == "old")
                    return null;
                using JsonDocument document = JsonDocument.Parse(answer);
                return document.RootElement.EnumerateArray().Select(item => item.Clone()).ToList();
            }
            finally
            {
                await DBusCalls.CallAsync(_bus, Service, "/Scripting", "org.kde.kwin.Scripting", "unloadScript", "s",
                    (ref MessageWriter w) => w.WriteString(plugin)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            _waiting = null;
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _one.Release();
        }
    }

    private static T Wait<T>(Func<Task<T>> call) => Task.Run(call).GetAwaiter().GetResult();

    private sealed record Found(DesktopWindow Window, bool Hidden, bool Active, bool Plain, bool Desktop);

    // Bottom to top, as KWin lists them.
    private List<Found> Read(string? activate = null)
    {
        var result = new List<Found>();
        foreach (JsonElement item in Wait(() => ReadAsync(activate)) ?? [])
        {
            string uuid = item.GetProperty("id").GetString() ?? "";
            int N(string name) => (int)Math.Round(item.GetProperty(name).GetDouble());
            nint id;
            lock (_ids)
            {
                id = _ids.TryGetValue(uuid, out nint known) ? known : _ids[uuid] = _ids.Count + 1;
                _known[id] = (uuid, (N("cx"), N("cy")));
            }
            bool hidden = item.GetProperty("hidden").GetBoolean(), plain = item.GetProperty("plain").GetBoolean();
            DesktopWindow window = WindowNames.Describe(id, item.GetProperty("title").GetString() ?? "", item.GetProperty("pid").GetInt32(),
                new Area(N("x"), N("y"), N("w"), N("h")), hidden, item.GetProperty("cls").GetString() ?? "", item.GetProperty("name").GetString() ?? "");
            result.Add(new Found(window with { Switchable = plain }, hidden, item.GetProperty("active").GetBoolean(), plain, item.GetProperty("desktop").GetBoolean()));
        }
        return result;
    }

    public bool Positions => true;

    public IReadOnlyList<DesktopWindow> Windows()
        => Enumerable.Reverse(Read()).Where(f => f.Plain && !f.Desktop && f.Window.Title.Length > 0).Select(f => f.Window).Take(64).ToList();

    public DesktopWindow? Front() => _locked() ? null : Read().LastOrDefault(f => f.Active && !f.Hidden)?.Window;

    public DesktopWindow? At(int x, int y) => _locked() ? null : Read().LastOrDefault(f => !f.Hidden && f.Window.Bounds.Contains(x, y))?.Window;

    public bool Activate(DesktopWindow window)
    {
        string? uuid;
        lock (_ids)
            uuid = _known.TryGetValue(window.Id, out var known) ? known.Uuid : null;
        // Only characters of a UUID go into the script.
        if (uuid == null || !uuid.All(c => char.IsAsciiHexDigit(c) || c is '-' or '{' or '}'))
            return false;
        Read(uuid);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (Front()?.Id == window.Id)
                return true;
            Thread.Sleep(40);
        }
        return false;
    }

    public IReadOnlyList<ScreenControl> Controls(DesktopWindow window)
    {
        (int X, int Y)? origin;
        lock (_ids)
            origin = _known.TryGetValue(window.Id, out var known) ? known.Client : null;
        return _atSpi.Controls(window, new AtSpi.Origin(origin));
    }

    public void Dispose()
    {
        try { _bus.RemoveMethodHandler(ObjectPathName); }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
    }
}
