using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Glint.Services;

// DPAPI binds stored provider keys to the current Windows user.
internal static class ProviderKey
{
    private const int NoPrompt = 1;

    internal static string? Protect(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (key.Any(char.IsControl))
            throw new InvalidDataException("The API key contains a line break or control character.");
        var bytes = Encoding.UTF8.GetBytes(key);
        return OperatingSystem.IsMacOS() ? MacProviderKey.Store(bytes) :
            Convert.ToBase64String(Transform(bytes, protect: true));
    }

    internal static string? Unprotect(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (OperatingSystem.IsMacOS()) return MacProviderKey.Read(key);
        var bytes = Transform(Convert.FromBase64String(key), protect: false);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void Delete(string? key)
    {
        if (OperatingSystem.IsMacOS() && key is not null) MacProviderKey.Delete(key);
    }

    private static byte[] Transform(byte[] bytes, bool protect)
    {
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        Blob output = default;
        try
        {
            var input = new Blob { Size = bytes.Length, Data = pinned.AddrOfPinnedObject() };
            bool success = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoPrompt, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoPrompt, out output);
            if (!success) throw new CryptographicException(Marshal.GetLastWin32Error());

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            pinned.Free();
            if (output.Data != IntPtr.Zero)
            {
                if (!protect)
                    for (int i = 0; i < output.Size; i++) Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
