using Axiom.Core.ComputerUse.Wayland;
using Tmds.DBus.Protocol;

namespace Axiom.Core.ComputerUse.X11;

/// <summary>
/// Linux desktops have one switch that says "a program reads the screen's controls". Chromium, Firefox and Qt programs
/// look at it when they start and show their controls only when it is on; Windows does this without being asked. Axiom
/// turns it on when Computer Use or the agent's use of the browser first needs it, from then on at every start, so that a
/// browser opened later works, and turns it off again at its end if it was Axiom that turned it on.
/// </summary>
public static class AccessibilitySwitch
{
    private const string Bus = "org.a11y.Bus", BusPath = "/org/a11y/bus", Status = "org.a11y.Status";
    private static readonly object Gate = new();
    private static string? _marker, _address;

    /// <summary>At the start of Axiom. Turns it on when an earlier run needed it.</summary>
    /// <param name="folder">Where that is remembered.</param>
    public static Task AtStart(string folder)
    {
        if (!OperatingSystem.IsLinux())
            return Task.CompletedTask;
        _marker = Path.Combine(folder, "accessibility-used");
        return File.Exists(_marker) && DBusAddress.Session is { } address ? Task.Run(() => WithBusAsync(address, bus => OnAsync(bus, address))) : Task.CompletedTask;
    }

    /// <summary>Never fails: without the switch the programs that do not need it still work.</summary>
    internal static async Task OnAsync(DBusConnection bus, string address)
    {
        try
        {
            if (await DBusCalls.PropertyAsync(bus, Bus, BusPath, Status, "IsEnabled").ConfigureAwait(false) is not { Type: VariantValueType.Bool } now)
                return;
            if (!now.GetBool())
            {
                await SetAsync(bus, true).ConfigureAwait(false);
                lock (Gate)
                    _address = address;
            }
            if (_marker is { } marker && !File.Exists(marker))
                await File.WriteAllTextAsync(marker, "").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or UnauthorizedAccessException) { }
    }

    /// <summary>At the end of Axiom.</summary>
    public static void AtExit()
    {
        string? address;
        lock (Gate)
            (address, _address) = (_address, null);
        if (address != null)
            Task.Run(() => WithBusAsync(address, OffAsync)).Wait(TimeSpan.FromSeconds(4));
    }

    private static async Task OffAsync(DBusConnection bus)
    {
        // A screen reader that was started meanwhile needs it.
        if (await DBusCalls.PropertyAsync(bus, Bus, BusPath, Status, "ScreenReaderEnabled").ConfigureAwait(false) is { Type: VariantValueType.Bool } reader && reader.GetBool()
            || await DBusCalls.CallAsync(bus, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s",
                (ref MessageWriter w) => w.WriteString("org.gnome.Orca.Service"), static (Message m, object? _) => m.GetBodyReader().ReadBool()).ConfigureAwait(false))
            return;
        await SetAsync(bus, false).ConfigureAwait(false);
    }

    private static Task SetAsync(DBusConnection bus, bool on)
        => DBusCalls.CallAsync(bus, Bus, BusPath, "org.freedesktop.DBus.Properties", "Set", "ssv", (ref MessageWriter w) =>
        {
            w.WriteString(Status);
            w.WriteString("IsEnabled");
            w.WriteVariantBool(on);
        });

    private static async Task WithBusAsync(string address, Func<DBusConnection, Task> work)
    {
        try
        {
            using var bus = new DBusConnection(address);
            await bus.ConnectAsync().AsTask().WaitAsync(DBusCalls.Limit).ConfigureAwait(false);
            await work(bus).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DBusExceptionBase or TimeoutException or IOException or System.Net.Sockets.SocketException) { }
    }
}
