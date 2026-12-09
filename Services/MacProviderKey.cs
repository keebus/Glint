using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Glint.Services;

// Each replacement gets its own login Keychain item so a failed settings save
// leaves the previously saved key usable.
internal static class MacProviderKey
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Service = "com.keebus.glint.provider";

    internal static string Store(byte[] secret)
    {
        var account = Guid.NewGuid().ToString("N");
        try
        {
            Check(SecKeychainAddGenericPassword(IntPtr.Zero, Service.Length, Service,
                account.Length, account, secret.Length, secret, IntPtr.Zero));
            return account;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    internal static string Read(string account)
    {
        Validate(account);
        Check(SecKeychainFindGenericPassword(IntPtr.Zero, Service.Length, Service, account.Length, account,
            out int length, out var data, IntPtr.Zero));
        try { return Marshal.PtrToStringUTF8(data, length); }
        finally { SecKeychainItemFreeContent(IntPtr.Zero, data); }
    }

    internal static void Delete(string account)
    {
        if (!Guid.TryParseExact(account, "N", out _)) return;
        int status = FindItem(IntPtr.Zero, Service.Length, Service, account.Length, account,
            IntPtr.Zero, IntPtr.Zero, out var item);
        if (status != 0) return;
        try { SecKeychainItemDelete(item); }
        finally { CFRelease(item); }
    }

    private static void Validate(string account)
    {
        if (!Guid.TryParseExact(account, "N", out _))
            throw new CryptographicException("This provider key could not be located in the macOS Keychain. Save the API key again.");
    }

    private static void Check(int status)
    {
        if (status != 0)
            throw new CryptographicException($"The macOS Keychain could not access the provider key (status {status}).");
    }

    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, int serviceLength,
        string service, int accountLength, string account, int secretLength, byte[] secret, IntPtr item);

    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychain, int serviceLength,
        string service, int accountLength, string account, out int secretLength, out IntPtr secret, IntPtr item);

    [DllImport(Security, EntryPoint = "SecKeychainFindGenericPassword")]
    private static extern int FindItem(IntPtr keychain, int serviceLength, string service,
        int accountLength, string account, IntPtr secretLength, IntPtr secret, out IntPtr item);

    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr secret);

    [DllImport(Security)]
    private static extern int SecKeychainItemDelete(IntPtr item);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr item);
}
