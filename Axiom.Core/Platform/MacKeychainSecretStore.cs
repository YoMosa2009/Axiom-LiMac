using System.Runtime.InteropServices;
using System.Text;

namespace Axiom.Core.Platform;

/// <summary>
/// Secrets in the user's login keychain. Uses the file keychain calls, which work for an app without a paid
/// developer certificate; the newer data-protection keychain does not. Not yet run on a Mac.
/// </summary>
internal sealed partial class MacKeychainSecretStore : SystemSecretStore
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ItemNotFound = -25300;
    private static readonly byte[] Service = Encoding.UTF8.GetBytes("Axiom");

    protected override string StoreName => "your Mac's keychain";

    protected override void SaveCore(string name, string value)
    {
        byte[] account = Encoding.UTF8.GetBytes(name), secret = Encoding.UTF8.GetBytes(value);
        int status = Find(account, out _, out IntPtr item);
        if (status == 0)
        {
            try
            {
                Check(SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, (uint)secret.Length, secret));
            }
            finally
            {
                CFRelease(item);
            }
            return;
        }
        if (status != ItemNotFound)
            Check(status);
        Check(SecKeychainAddGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account, (uint)secret.Length, secret, IntPtr.Zero));
    }

    protected override string? LoadCore(string name)
    {
        int status = Find(Encoding.UTF8.GetBytes(name), out string? value, out IntPtr item);
        if (status == ItemNotFound)
            return null;
        Check(status);
        CFRelease(item);
        return value;
    }

    protected override void DeleteCore(string name)
    {
        int status = Find(Encoding.UTF8.GetBytes(name), out _, out IntPtr item);
        if (status == ItemNotFound)
            return;
        Check(status);
        try
        {
            Check(SecKeychainItemDelete(item));
        }
        finally
        {
            CFRelease(item);
        }
    }

    private static int Find(byte[] account, out string? value, out IntPtr item)
    {
        value = null;
        item = IntPtr.Zero;
        try
        {
            int status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)account.Length, account, out uint length, out IntPtr data, out item);
            if (status != 0)
                return status;
            value = Marshal.PtrToStringUTF8(data, (int)length);
            SecKeychainItemFreeContent(IntPtr.Zero, data);
            return 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new SecretStoreException("The Mac keychain is not available.");
        }
    }

    private static void Check(int status)
    {
        if (status != 0)
            throw new SecretStoreException($"The Mac keychain refused the request (code {status}).");
    }

    [LibraryImport(Security)]
    private static partial int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceLength, byte[] service, uint accountLength, byte[] account, uint passwordLength, byte[] password, IntPtr item);
    [LibraryImport(Security)]
    private static partial int SecKeychainFindGenericPassword(IntPtr keychain, uint serviceLength, byte[] service, uint accountLength, byte[] account, out uint passwordLength, out IntPtr password, out IntPtr item);
    [LibraryImport(Security)] private static partial int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attributes, uint length, byte[] data);
    [LibraryImport(Security)] private static partial int SecKeychainItemDelete(IntPtr item);
    [LibraryImport(Security)] private static partial int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);
    [LibraryImport(CoreFoundation)] private static partial void CFRelease(IntPtr reference);
}
