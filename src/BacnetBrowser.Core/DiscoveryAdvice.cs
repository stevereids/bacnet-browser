namespace BacnetBrowser.Core;

/// <summary>What to tell someone when a search finds nothing, based on how they are connected.</summary>
public sealed record DiscoveryAdvice(string Heading, string Summary, IReadOnlyList<(string Title, string Text)> Steps)
{
    /// <param name="instance">The one device looked for, or null for all.</param>
    /// <param name="routersAnswered">A router replied even though no device did.</param>
    /// <param name="problem">Why there is no connection at all, if that is the case.</param>
    public static DiscoveryAdvice For(BrowserSettings s, IReadOnlyList<string> adapters, string connection, uint? instance = null, bool routersAnswered = false, string? problem = null)
    {
        var steps = new List<(string, string)>();
        void Step(string title, string text) => steps.Add((title, text));

        if (s.SecureConnect) return ForSecureConnect(s, instance, routersAnswered, problem);

        if (problem is not null)
        {
            Step("Check the reason", problem);
            Step("Check the settings", "Open Settings and make sure Interface is the adapter on your BACnet network. Port is normally 47808, or 0 for a foreign device connection.");
            return new("Not connected", "The program could not open its BACnet connection, so nothing was sent.", steps);
        }

        if (instance is { } wanted)
            Step("Check the device instance", $"Make sure {wanted} is right, and that the device is switched on. Send Who-Is without a number to see what else is there.");
        if (routersAnswered)
            Step("Check the networks behind the router", "A BACnet router answered, so your connection works. The devices behind it did not: check that they are powered, and that the router's own ports are set up and wired correctly.");

        var others = adapters.Where(a => a != s.Interface && !a.StartsWith("127.", StringComparison.Ordinal)).ToList();
        var adapter = $"You are using {s.Interface}. It must be the adapter on the same network as your BACnet devices.";
        if (s.Interface.StartsWith("127.", StringComparison.Ordinal)) adapter = $"You are using {s.Interface}, which only reaches programs on this PC. Choose the adapter on your BACnet network.";
        else if (s.Interface.StartsWith("169.254.", StringComparison.Ordinal)) adapter += " An address starting 169.254 usually means that the PC has not been given a proper one, so give it a fixed address that suits the site.";
        if (others.Count > 0) adapter += $" This PC also has {string.Join(", ", others)}.";
        Step("Interface", adapter);

        if (s.UseForeignDevice)
        {
            Step("BBMD address", $"You are connecting as a foreign device through {s.ForeignDevice}:{s.BbmdPort}. Check that this is the BBMD's address and port, and that you can ping it.");
            Step("BBMD set-up", "The BBMD must accept foreign device registrations and have a free place in its table. It does not tell this program when it refuses one.");
            Step("Port", s.Port == 0 ? "Port is 0, which is right for a foreign device connection." : $"Port is {s.Port}. For a foreign device connection, set it to 0 unless the site needs a fixed port.");
            Step("Firewall", $"Allow this program through the firewall on this PC, and UDP port {s.BbmdPort} through any firewall between here and the BBMD.");
            Step("On the same subnet instead?", "If this PC is on the same subnet as the devices, clear Foreign device and set Port to 47808.");
        }
        else
        {
            if (connection.Contains("in use by another program", StringComparison.Ordinal))
                Step("Another BACnet program", $"Something else on this PC is using port {s.BroadcastPort}, so replies may not reach this one. Close it, or connect as a foreign device.");
            Step("Port", s.Port switch
            {
                0 => "Port is 0. For normal broadcasts, set it to 47808.",
                BrowserSettings.StandardPort => "Port is 47808, the BACnet standard. Some sites use another, such as 47809, so check with the site.",
                _ => $"Port is {s.Port}. Most sites use 47808, so check that this site is different.",
            });
            Step("Devices on another subnet", "Broadcasts do not cross IP routers. To reach another subnet, enter the address of a BBMD there under Foreign device and set Port to 0.");
            Step("Firewall", OperatingSystem.IsWindows()
                ? "Allow BacnetBrowser.exe through the firewall on this PC, for both private and public networks if you are not sure which this is."
                : $"Allow incoming UDP on port {s.BroadcastPort} through the firewall on this computer.");
            Step("Other BACnet software", "If a management station or another BACnet tool is running on this PC, it may be taking the replies. Close it and try again.");
        }
        LocalNetworkStep(steps);
        Step("The network itself", "Check the cable, Wi-Fi, VPN or VLAN, and ping a device you know. This program uses BACnet/IP, so it cannot see devices that are only on BACnet/SC, or on MS/TP without a router.");

        return new(
            instance is { } n ? $"Device {n} did not answer" : "No BACnet devices answered",
            routersAnswered ? "A router replied, but no devices did. Work through these steps, then try again." : "The request was sent, but nothing came back. Work through these steps, then try again.",
            steps);
    }

    // macOS 15 and later ask once, and block the program silently if the answer was no.
    private static void LocalNetworkStep(List<(string, string)> steps)
    {
        if (OperatingSystem.IsMacOS())
            steps.Add(("Local network permission", "Open System Settings > Privacy & Security > Local Network and make sure BACnet Browser is switched on."));
    }

    private static DiscoveryAdvice ForSecureConnect(BrowserSettings s, uint? instance, bool routersAnswered, string? problem)
    {
        var steps = new List<(string, string)>();
        void Step(string title, string text) => steps.Add((title, text));

        if (problem is not null)
        {
            Step("Check the reason", problem);
            Step("Hub address", $"The primary hub is set to {s.ScHub}. Check the name or IP address and the port with whoever looks after the hub.");
            Step("Firewall", "BACnet/SC uses one outgoing TCP connection. Any firewall between this PC and the hub must allow it on the hub's port.");
            Step("This program's certificate", "The hub must trust the CA that issued it. If the hub keeps a list of permitted nodes, this PC may need adding. The hub's own log usually says why it refused.");
            Step("CA certificate", "The CA certificate file must hold the CA that issued the hub's certificate. Ask for the site's BACnet/SC CA certificate if you are not sure.");
            Step("Clocks", "Certificates are only valid between certain dates, so check the time on this PC and on the hub.");
            if (OperatingSystem.IsWindows()) Step("Windows version", "BACnet/SC needs TLS 1.3, which Windows provides from Windows 11 and Windows Server 2022.");
            LocalNetworkStep(steps);
            return new("Not connected to the BACnet/SC hub", "No search was sent, because the program could not join the hub. Work through these steps, then try again.", steps);
        }

        if (instance is { } wanted)
            Step("Check the device instance", $"Make sure {wanted} is right, and that the device is switched on. Send Who-Is without a number to see what else is there.");
        if (routersAnswered)
            Step("Check the networks behind the router", "A BACnet router answered, but the devices behind it did not. Check that they are powered, and that the router's own ports are set up and wired correctly.");
        Step("Are the devices on this hub?", "Your connection to the hub works. Check in the hub's own status page or log that the devices are connected to it too, and not to a different hub.");
        Step("Failover hub", "If the devices have moved to the failover hub while this program is on the primary, or the other way round, they cannot see each other. The left of the status bar shows which one you are on.");
        Step("Devices on BACnet/IP or MS/TP", "These can only be reached through a BACnet router that is also connected to the hub. Without one, set Connection to BACnet/IP instead.");
        return new(
            instance is { } n ? $"Device {n} did not answer" : "No BACnet devices answered",
            "The hub accepted this program and the request was sent, but nothing came back. Work through these steps, then try again.",
            steps);
    }
}
