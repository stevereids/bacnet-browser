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

/// <summary>The one condition an object's tree colour stands for.</summary>
public enum ObjectStatus { Normal, InAlarm, Overridden, Fault }

public static class StatusFlags
{
    public const uint Property = 111;

    /// <summary>When several flags are set, fault comes before overridden, and overridden before in-alarm.</summary>
    public static ObjectStatus Read(IEnumerable<BacnetValue>? values)
    {
        if (values?.FirstOrDefault().Value is not BacnetBitString bits) return ObjectStatus.Normal;
        bool Set(byte bit) => bit < bits.bits_used && bits.GetBit(bit); // in-alarm, fault, overridden, out-of-service
        return Set(1) ? ObjectStatus.Fault : Set(2) ? ObjectStatus.Overridden : Set(0) ? ObjectStatus.InAlarm : ObjectStatus.Normal;
    }

    /// <summary>False for the common object types that the standard gives no status flags.</summary>
    public static bool Has(BacnetObjectTypes type) => type is not (BacnetObjectTypes.OBJECT_DEVICE or BacnetObjectTypes.OBJECT_FILE
        or BacnetObjectTypes.OBJECT_CALENDAR or BacnetObjectTypes.OBJECT_NOTIFICATION_CLASS or BacnetObjectTypes.OBJECT_STRUCTURED_VIEW);
}

/// <summary>One row of the property list.</summary>
public sealed record PropertyRow(uint Id, string Name, string Value, IReadOnlyList<BacnetValue> Raw, bool IsError);

/// <summary>A device refused a request, or never answered it.</summary>
public sealed class BacnetRequestException(string message, bool timedOut) : Exception(message)
{
    public bool TimedOut { get; } = timedOut;
}
