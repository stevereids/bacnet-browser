using System.Runtime.InteropServices;
using System.Text;

namespace BacnetBrowser.Core;

/// <summary>
/// Keeps a password in the settings file in a form that only this Windows user on this PC can read.
/// Other systems have no equivalent that is always there, so nothing is kept on those.
/// </summary>
internal static class Secret
{
    public static string Protect(string text) =>
        text.Length > 0 && OperatingSystem.IsWindows() && Convert(Encoding.UTF8.GetBytes(text), protect: true) is { } d ? System.Convert.ToBase64String(d) : "";

    public static string Unprotect(string text)
    {
        if (text.Length == 0 || !OperatingSystem.IsWindows()) return "";
        try { return Convert(System.Convert.FromBase64String(text), protect: false) is { } d ? Encoding.UTF8.GetString(d) : ""; }
        catch (FormatException) { return ""; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    private const int NoPrompt = 1;

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[]? Convert(byte[] data, bool protect)
    {
        var input = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);
            Blob output;
            if (protect ? !CryptProtectData(ref input, null, 0, 0, 0, NoPrompt, out output) : !CryptUnprotectData(ref input, 0, 0, 0, 0, NoPrompt, out output)) return null;
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            LocalFree(output.Data);
            return result;
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }
}
