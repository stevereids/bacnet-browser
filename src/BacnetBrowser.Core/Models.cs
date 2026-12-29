using System.IO.BACnet;

namespace BacnetBrowser.Core;

/// <summary>A device that answered Who-Is. Network 0 is the local network.</summary>
public sealed record DeviceInfo(uint Instance, ushort Network, BacnetAddress Address, uint MaxApdu,
    BacnetSegmentations Segmentation, ushort VendorId)
{
    public BacnetObjectId ObjectId => new(BacnetObjectTypes.OBJECT_DEVICE, Instance);
    public string AddressText => Address.ToString(false);
}

/// <summary>One row of the property list.</summary>
public sealed record PropertyRow(uint Id, string Name, string Value, IReadOnlyList<BacnetValue> Raw, bool IsError);

/// <summary>A device refused a request, or never answered it.</summary>
public sealed class BacnetRequestException(string message, bool timedOut) : Exception(message)
{
    public bool TimedOut { get; } = timedOut;
}
