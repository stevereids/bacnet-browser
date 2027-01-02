using System.IO.BACnet;

namespace BacnetBrowser.Core;

/// <summary>A device that answered Who-Is. Network 0 is the local network.</summary>
public sealed record DeviceInfo(uint Instance, ushort Network, BacnetAddress Address, uint MaxApdu,
    BacnetSegmentations Segmentation, ushort VendorId)
{
    public BacnetObjectId ObjectId => new(BacnetObjectTypes.OBJECT_DEVICE, Instance);

    /// <summary>The address in words: an IP address and port, a BACnet/SC virtual address, or an MS/TP number.</summary>
    public string AddressText => Address.RoutedSource is { } own ? $"{Text(own)} via {Text(Address)}" : Text(Address);

    /// <summary>True if it is on the BACnet/SC network itself, and so has no IP address we can know.</summary>
    private bool IsSecureConnect => Address.type == BacnetAddressTypes.None;

    private static string Text(BacnetAddress a) =>
        a.adr.Length == 6 && (a.type == BacnetAddressTypes.None && !IsIp(a.adr)) ? Convert.ToHexString(a.adr) : a.ToString();

    // Routed addresses come without their type, and both IP and BACnet/SC ones are six bytes. Random SC
    // addresses are marked by the low half of their first byte, and IP ones normally end in a BACnet port.
    private static bool IsIp(byte[] adr) => adr.Length == 6 && ((adr[0] & 15) != 2 || (adr[4] << 8 | adr[5]) is >= 47808 and <= 47823);

    /// <summary>
    /// The IP address to try for the device's web page. Behind a router, that is the device's own address
    /// there if it has one, and otherwise the router's. Null if neither is known, as with BACnet/SC.
    /// </summary>
    public (System.Net.IPAddress Address, bool IsRouter)? WebAddress =>
        Address.RoutedSource is { } own && IsIp(own.adr) ? (new(own.adr.AsSpan(0, 4)), false)
        : IsSecureConnect ? null
        : (new(Address.adr.AsSpan(0, 4)), Address.RoutedSource is not null);

    /// <summary>Where to look for this device's BBMD table, and a note if that needs explaining.</summary>
    public (string Address, string? Note) BbmdAddress
    {
        get
        {
            if (Address.RoutedSource is not { } device) return (Address.ToString(), null);
            // Behind a router, a six-byte address is normally an IP address and port of the device's own.
            return IsIp(device.adr)
                ? (device.ToString(BacnetAddressTypes.IP), $"This device is on network {Network}, reached through the router at {Address}. This is the device's own address there, so it only answers if IP traffic can reach it.")
                : (Address.ToString(), $"This device has no IP address of its own. The table is that of the router it is reached through, at {Address}.");
        }
    }
}

/// <summary>The one condition an object's tree colour stands for.</summary>
public enum ObjectStatus { Normal, OutOfService, InAlarm, Overridden, Fault }

/// <summary>Works out an object's status from its status flags and its manual operator command.</summary>
public static class StatusReader
{
    public const uint Flags = 111, PriorityArray = 87;

    /// <summary>Manual operator. A command here counts as an override.</summary>
    public const uint ManualPriority = 8;

    /// <summary>When several apply, the order is fault, overridden, in alarm, out of service.</summary>
    /// <param name="flags">The status-flags property, if the object has it.</param>
    /// <param name="priority">The whole priority array, or only its entry for <see cref="ManualPriority"/>.</param>
    public static ObjectStatus Read(IList<BacnetValue>? flags, IList<BacnetValue>? priority)
    {
        var bits = flags is { Count: > 0 } && flags[0].Value is BacnetBitString b ? b : default;
        bool Set(byte bit) => bit < bits.bits_used && bits.GetBit(bit); // in-alarm, fault, overridden, out-of-service
        var commanded = priority switch
        {
            { Count: 1 } => priority[0].Value is not null,
            { Count: >= (int)ManualPriority } => priority[(int)ManualPriority - 1].Value is not null,
            _ => false,
        };
        return Set(1) ? ObjectStatus.Fault
            : Set(2) || commanded ? ObjectStatus.Overridden
            : Set(0) ? ObjectStatus.InAlarm
            : Set(3) ? ObjectStatus.OutOfService
            : ObjectStatus.Normal;
    }

    /// <summary>The properties worth asking an object of this type for.</summary>
    public static uint[] PropertiesFor(BacnetObjectTypes type) => type switch
    {
        // The standard gives these no status flags.
        BacnetObjectTypes.OBJECT_DEVICE or BacnetObjectTypes.OBJECT_FILE or BacnetObjectTypes.OBJECT_CALENDAR
            or BacnetObjectTypes.OBJECT_NOTIFICATION_CLASS or BacnetObjectTypes.OBJECT_STRUCTURED_VIEW => [],
        // Analog, binary and multi-state outputs and values, the other value types, and lighting outputs.
        _ when (uint)type is 1 or 2 or 4 or 5 or 14 or 19 or (>= 39 and <= 50) or 54 or 55 => [Flags, PriorityArray],
        _ => [Flags],
    };
}

/// <summary>One row of the property list.</summary>
public sealed record PropertyRow(uint Id, string Name, string Value, IReadOnlyList<BacnetValue> Raw, bool IsError);

/// <summary>A device refused a request, or never answered it.</summary>
public sealed class BacnetRequestException(string message, bool timedOut) : Exception(message)
{
    public bool TimedOut { get; } = timedOut;
}
