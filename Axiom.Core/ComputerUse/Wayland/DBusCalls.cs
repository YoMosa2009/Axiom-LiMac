using Tmds.DBus.Protocol;

namespace Axiom.Core.ComputerUse.Wayland;

/// <summary>The few D-Bus calls the Wayland code makes. Every call has a time limit.</summary>
internal static class DBusCalls
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    public delegate void Body(ref MessageWriter writer);

    // Tmds hands a reply on from the thread that reads the connection, and a caller that then waits for another reply
    // on that thread would wait for itself: both calls go on from a pool thread.
    public static async Task<T> CallAsync<T>(DBusConnection bus, string destination, string path, string face, string member,
        string? signature, Body? body, MessageValueReader<T> read)
    {
        T result = await bus.CallMethodAsync(Message(bus, destination, path, face, member, signature, body), read, null).WaitAsync(Limit).ConfigureAwait(false);
        await Task.Yield();
        return result;
    }

    public static async Task CallAsync(DBusConnection bus, string destination, string path, string face, string member,
        string? signature = null, Body? body = null)
    {
        await bus.CallMethodAsync(Message(bus, destination, path, face, member, signature, body)).WaitAsync(Limit).ConfigureAwait(false);
        await Task.Yield();
    }

    private static MessageBuffer Message(DBusConnection bus, string destination, string path, string face, string member, string? signature, Body? body)
    {
        MessageWriter writer = bus.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(destination, path, face, member, signature);
            body?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>The unique name that owns a well-known one, or null when nothing does (a service that starts on demand is started).</summary>
    public static async Task<string?> OwnerAsync(DBusConnection bus, string name)
    {
        try
        {
            await CallAsync(bus, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "StartServiceByName", "su",
                (ref MessageWriter w) => { w.WriteString(name); w.WriteUInt32(0); }).ConfigureAwait(false);
        }
        catch (DBusExceptionBase) { } // Not activatable; it may still be running.
        try
        {
            return await CallAsync(bus, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetNameOwner", "s",
                (ref MessageWriter w) => w.WriteString(name), static (Message m, object? _) => m.GetBodyReader().ReadString()).ConfigureAwait(false);
        }
        catch (DBusExceptionBase)
        {
            return null;
        }
    }

    /// <summary>One property; null when the interface or the property is not there.</summary>
    public static async Task<VariantValue?> PropertyAsync(DBusConnection bus, string destination, string path, string face, string name)
    {
        try
        {
            return await CallAsync(bus, destination, path, "org.freedesktop.DBus.Properties", "Get", "ss",
                (ref MessageWriter w) => { w.WriteString(face); w.WriteString(name); },
                static (Message m, object? _) => m.GetBodyReader().ReadVariantValue()).ConfigureAwait(false);
        }
        catch (DBusExceptionBase)
        {
            return null;
        }
    }
}
