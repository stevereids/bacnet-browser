using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BacnetBrowser.Core;

/// <summary>The options on the Settings window, saved as JSON in the user's profile.</summary>
public sealed class BrowserSettings
{
    /// <summary>IPv4 address of the network adapter to use. Empty means "first one found".</summary>
    public string Interface { get; set; } = "";

    /// <summary>
    /// UDP port for broadcasts, unicasts and listening. 0 takes any free local port, which is what a
    /// foreign device connection normally uses.
    /// </summary>
    public int Port { get; set; } = StandardPort;

    public const int StandardPort = 47808; // 0xBAC0

    /// <summary>Port that local broadcasts are sent to.</summary>
    [JsonIgnore]
    public int BroadcastPort => Port == 0 ? StandardPort : Port;

    public int ApduTimeout { get; set; } = 3000;

    /// <summary>Property shown beside each item in the tree. 77 = object-name.</summary>
    public int DefaultProperty { get; set; } = 77;

    /// <summary>When true, the default property is read and shown for every object in the tree.</summary>
    public bool AddTreeDetails { get; set; }

    /// <summary>When true, each object's status flags are read and set the colour of its text in the tree.</summary>
    public bool ColouriseStatus { get; set; }

    /// <summary>BBMD to register with. Empty means local broadcast instead.</summary>
    public string ForeignDevice { get; set; } = "";
    public int BbmdPort { get; set; } = 47808;
    public int Ttl { get; set; } = 360;

    /// <summary>True for BACnet/SC. Everything above about ports and BBMDs is then unused.</summary>
    public bool SecureConnect { get; set; }

    /// <summary>The hubs' addresses, as in wss://hub.example:4443. The failover hub is optional.</summary>
    public string ScHub { get; set; } = "";
    public string ScFailoverHub { get; set; } = "";

    /// <summary>This program's certificate: a .pfx or .p12 with its key, or a .pem, .crt or .cer with the key in <see cref="ScPrivateKey"/>.</summary>
    public string ScCertificate { get; set; } = "";
    public string ScPrivateKey { get; set; } = "";

    /// <summary>Certificates of the authorities that issue the site's hub certificates.</summary>
    public string ScAuthority { get; set; } = "";

    [JsonIgnore]
    public string ScPassword { get; set; } = "";

    /// <summary>How the password is saved.</summary>
    public string ScPasswordProtected { get => Secret.Protect(ScPassword); set => ScPassword = Secret.Unprotect(value ?? ""); }

    [JsonIgnore]
    public bool UseForeignDevice => !SecureConnect && !string.IsNullOrWhiteSpace(ForeignDevice);

    public BrowserSettings Clone() => (BrowserSettings)MemberwiseClone();

    /// <summary>Returns a message describing the first problem, or null if everything is usable.</summary>
    public string? Validate()
    {
        if (Interface.Length > 0 && !IsIPv4(Interface)) return "Interface must be an IPv4 address.";
        if (Port is < 0 or > 65535) return "Port must be between 0 and 65535.";
        if (ApduTimeout is < 100 or > 60000) return "APDU timeout must be between 100 and 60000 ms.";
        if (DefaultProperty is < 0 or > 4194303) return "Default property must be between 0 and 4194303.";
        if (SecureConnect)
        {
            if (!IsHub(ScHub)) return "Primary hub must be an address such as wss://hub.example:4443.";
            if (ScFailoverHub.Length > 0 && !IsHub(ScFailoverHub)) return "Failover hub must be an address such as wss://hub.example:4443, or empty.";
            if (ScCertificate.Length == 0) return "Choose this program's certificate file.";
            if (ScAuthority.Length == 0) return "Choose the CA certificate file.";
        }
        if (UseForeignDevice)
        {
            if (!IsIPv4(ForeignDevice)) return "Foreign device must be the BBMD's IPv4 address.";
            if (BbmdPort is < 1 or > 65535) return "BBMD port must be between 1 and 65535.";
            // The library carries the TTL as a signed 16-bit value.
            if (Ttl is < 10 or > 32767) return "TTL must be between 10 and 32767 seconds.";
        }
        return null;
    }

    private static bool IsHub(string text) => Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme == "wss" && u.Host.Length > 0;

    /// <summary>Tries the certificate files, so that a mistake shows up before the settings are saved.</summary>
    public string? CheckCertificates()
    {
        if (!SecureConnect) return null;
        try { ScCredentials.Load(this).Dispose(); return null; }
        catch (InvalidOperationException e) { return e.Message; }
    }

    private static bool IsIPv4(string text) =>
        text.Split('.').Length == 4 && IPAddress.TryParse(text, out var a) && a.AddressFamily == AddressFamily.InterNetwork;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BacnetBrowser", "settings.json");

    public static BrowserSettings Load(string? path = null)
    {
        try
        {
            return JsonSerializer.Deserialize<BrowserSettings>(File.ReadAllText(path ?? DefaultPath)) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>IPv4 addresses of the adapters that are up, real networks before loopback.</summary>
    public static IReadOnlyList<string> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown)
            .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.Address.ToString())
            .Distinct()
            .ToList();
}
