using System.Runtime.InteropServices;

namespace Axiom.Core.Platform;

/// <summary>
/// Secrets in the desktop's Secret Service (GNOME Keyring, KWallet, KeePassXC) through libsecret.
/// </summary>
internal sealed partial class LinuxSecretServiceStore : SystemSecretStore
{
    private const string Secret = "libsecret-1.so.0", GLib = "libglib-2.0.so.0";
    private const string SchemaName = "work.axiominference.axiom";

    private static readonly Lazy<IntPtr> Schema = new(CreateSchema);

    protected override string StoreName => "your desktop's keyring";

    protected override void SaveCore(string name, string value) => Run(name, (IntPtr attributes, out IntPtr error) =>
    {
        // A null collection is the user's default keyring, which lasts across sign-ins.
        bool stored = secret_password_storev_sync(Schema.Value, attributes, null, "Axiom: " + name, value, IntPtr.Zero, out error);
        if (!stored && error == IntPtr.Zero)
            throw new SecretStoreException("The keyring did not accept the key.");
        return (string?)null;
    });

    protected override void DeleteCore(string name) => Run(name, (IntPtr attributes, out IntPtr error) =>
    {
        secret_password_clearv_sync(Schema.Value, attributes, IntPtr.Zero, out error);
        return (string?)null;
    });

    protected override string? LoadCore(string name) => Run(name, (IntPtr attributes, out IntPtr error) =>
    {
        IntPtr found = secret_password_lookupv_sync(Schema.Value, attributes, IntPtr.Zero, out error);
        if (found == IntPtr.Zero)
            return null;
        try
        {
            return Marshal.PtrToStringUTF8(found);
        }
        finally
        {
            secret_password_free(found);
        }
    });

    private delegate string? SecretCall(IntPtr attributes, out IntPtr error);

    private static string? Run(string name, SecretCall call)
    {
        IntPtr key = IntPtr.Zero, value = IntPtr.Zero, table = IntPtr.Zero;
        try
        {
            table = g_hash_table_new(NativeLibrary.GetExport(NativeLibrary.Load(GLib), "g_str_hash"), NativeLibrary.GetExport(NativeLibrary.Load(GLib), "g_str_equal"));
            key = Marshal.StringToCoTaskMemUTF8("name");
            value = Marshal.StringToCoTaskMemUTF8(name);
            g_hash_table_insert(table, key, value);
            string? result = call(table, out IntPtr error);
            if (error != IntPtr.Zero)
            {
                g_error_free(error);
                throw new SecretStoreException("No unlocked keyring was found.");
            }
            return result;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new SecretStoreException("The keyring library (libsecret) is not installed.");
        }
        finally
        {
            if (table != IntPtr.Zero)
                g_hash_table_unref(table);
            Marshal.FreeCoTaskMem(key);
            Marshal.FreeCoTaskMem(value);
        }
    }

    /// <summary>
    /// SecretSchema: name, flags, 32 × { attribute name, type }, one int and seven pointers reserved.
    /// Kept for the life of the process, because libsecret holds on to it.
    /// </summary>
    private static IntPtr CreateSchema()
    {
        int pointer = IntPtr.Size, size = pointer * 2 + 32 * pointer * 2 + pointer * 8;
        IntPtr schema = Marshal.AllocHGlobal(size);
        for (int offset = 0; offset < size; offset++)
            Marshal.WriteByte(schema, offset, 0);
        Marshal.WriteIntPtr(schema, 0, Marshal.StringToCoTaskMemUTF8(SchemaName));
        Marshal.WriteIntPtr(schema, pointer * 2, Marshal.StringToCoTaskMemUTF8("name")); // type 0 = string
        return schema;
    }

    [LibraryImport(GLib)] private static partial IntPtr g_hash_table_new(IntPtr hash, IntPtr equal);
    [LibraryImport(GLib)] private static partial int g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);
    [LibraryImport(GLib)] private static partial void g_hash_table_unref(IntPtr table);
    [LibraryImport(GLib)] private static partial void g_error_free(IntPtr error);

    [LibraryImport(Secret, StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool secret_password_storev_sync(IntPtr schema, IntPtr attributes, string? collection, string label, string password, IntPtr cancellable, out IntPtr error);

    [LibraryImport(Secret)]
    private static partial IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [LibraryImport(Secret)]
    private static partial int secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [LibraryImport(Secret)] private static partial void secret_password_free(IntPtr password);
}
