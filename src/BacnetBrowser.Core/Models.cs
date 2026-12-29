using System.IO.BACnet;

namespace BacnetBrowser.Core;

/// <summary>A device that answered Who-Is. Network 0 is the local network.</summary>
public sealed record DeviceInfo(uint Instance, ushort Network, BacnetAddress Address, uint MaxApdu,
    BacnetSegmentations Segmentation, ushort VendorId)
{
    public BacnetObjectId ObjectId => new(BacnetObjectTypes.OBJECT_DEVICE, Instance);
    public string AddressText => Address.ToString(false);

    /// <summary>Where to look for this device's BBMD table, and a note if that needs explaining.</summary>
    public (string Address, string? Note) BbmdAddress
    {
        get
        {
            if (Address.RoutedSource is not { } device) return (Address.ToString(), null);
            // Behind a router, a six-byte address is normally an IP address and port of the device's own.
            return device.adr.Length == 6
                ? (device.ToString(BacnetAddressTypes.IP), $"This device is on network {Network}, reached through the router at {Address}. This is the device's own address there, so it only answers if IP traffic can reach it.")
                : (Address.ToString(), $"This device has no IP address of its own. The table is that of the router it is reached through, at {Address}.");
        }
    }
}

/// <summary>One row of the property list.</summary>
public sealed record PropertyRow(uint Id, string Name, string Value, IReadOnlyList<BacnetValue> Raw, bool IsError);

/// <summary>A device refused a request, or never answered it.</summary>
public sealed class BacnetRequestException(string message, bool timedOut) : Exception(message)
{
    public bool TimedOut { get; } = timedOut;
}
