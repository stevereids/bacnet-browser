using System.IO.BACnet;

namespace BacnetBrowser.Core;

/// <summary>
/// BACnet/IP transport with two changes to the library's own: broadcasts still go to the BACnet port
/// when our own port is ephemeral, and it can run without listening on the shared port.
/// </summary>
internal sealed class BrowserIpTransport : BacnetIpUdpProtocolTransport
{
    private readonly int _broadcastPort;

    private BrowserIpTransport(int localPort, int broadcastPort, string localIp)
        : base(localPort, useExclusivePort: true, localEndpointIp: localIp) => _broadcastPort = broadcastPort;

    private BrowserIpTransport(int localPort, int broadcastPort, string localIp, bool _)
        : base(sharedPort: broadcastPort, exclusivePort: localPort, localEndpointIp: localIp) => _broadcastPort = broadcastPort;

    /// <summary>
    /// Own port only. Used as a foreign device: everything reaches us as unicast, and staying off the
    /// shared port avoids taking traffic from a BBMD or BACnet server on this same machine.
    /// </summary>
    public static BrowserIpTransport OwnPortOnly(BrowserSettings s, string ip) => new(s.Port, s.BroadcastPort, ip);

    /// <summary>Own port plus the shared network port, which is where broadcast I-Am replies arrive.</summary>
    public static BrowserIpTransport WithBroadcasts(BrowserSettings s, string ip) => new(s.Port, s.BroadcastPort, ip, true);

    protected override BacnetAddress _GetBroadcastAddress()
    {
        var address = base._GetBroadcastAddress();
        address.adr[4] = (byte)(_broadcastPort >> 8);
        address.adr[5] = (byte)_broadcastPort;
        return address;
    }
}
