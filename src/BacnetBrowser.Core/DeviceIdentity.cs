namespace BacnetBrowser.Core;

/// <summary>
/// The Device UUID this copy of the program has on a BACnet/SC network. It is made once and kept. A hub
/// drops the older of two connections with the same one, so a second copy running at the same time uses
/// a temporary one. The file is held open to tell them apart.
/// </summary>
internal static class DeviceIdentity
{
    private static FileStream? _held;
    private static readonly Lazy<byte[]> Value = new(Load);

    public static byte[] Uuid => Value.Value;

    private static byte[] Load()
    {
        var path = Path.Combine(Path.GetDirectoryName(BrowserSettings.DefaultPath)!, "device-uuid.txt");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var reader = new StreamReader(_held, leaveOpen: true);
            if (Guid.TryParse(reader.ReadToEnd().Trim(), out var known)) return known.ToByteArray(bigEndian: true);
            var made = Guid.NewGuid();
            _held.SetLength(0);
            _held.Write(System.Text.Encoding.ASCII.GetBytes(made.ToString()));
            _held.Flush();
            return made.ToByteArray(bigEndian: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Guid.NewGuid().ToByteArray(bigEndian: true);
        }
    }
}
