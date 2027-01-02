using System.Buffers.Binary;

namespace BacnetBrowser.Core;

internal enum ScFunction : byte
{
    Result, EncapsulatedNpdu, AddressResolution, AddressResolutionAck, Advertisement, AdvertisementSolicitation,
    ConnectRequest, ConnectAccept, DisconnectRequest, DisconnectAck, HeartbeatRequest, HeartbeatAck, Proprietary,
}

/// <summary>A BACnet/SC message (ASHRAE 135 Annex AB.2), without the header options, which are only checked.</summary>
internal sealed record ScMessage(ScFunction Function, ushort Id, byte[]? Origin, byte[]? Destination, ReadOnlyMemory<byte> Payload)
{
    public static readonly byte[] Broadcast = [255, 255, 255, 255, 255, 255];

    private const int OriginPresent = 8, DestinationPresent = 4, DestinationOptions = 2, DataOptions = 1;

    /// <summary>The marker of a header option that must be understood but is not, or 0.</summary>
    public byte NotUnderstood { get; private init; }

    public bool IsBroadcast => Destination is not null && Destination.AsSpan().SequenceEqual(Broadcast);

    public byte[] Encode()
    {
        var message = new List<byte>(16 + Payload.Length)
        {
            (byte)Function, (byte)((Origin is null ? 0 : OriginPresent) | (Destination is null ? 0 : DestinationPresent)), (byte)(Id >> 8), (byte)Id,
        };
        if (Origin is not null) message.AddRange(Origin);
        if (Destination is not null) message.AddRange(Destination);
        message.AddRange(Payload.Span);
        return [.. message];
    }

    /// <summary>The message, or null if it is malformed.</summary>
    public static ScMessage? Decode(ReadOnlyMemory<byte> data)
    {
        var d = data.Span;
        if (d.Length < 4 || (d[1] & 0xF0) != 0) return null;
        var flags = d[1];
        var at = 4;
        byte[]? origin = null, destination = null;
        if ((flags & OriginPresent) != 0) { if (at + 6 > d.Length) return null; origin = d.Slice(at, 6).ToArray(); at += 6; }
        if ((flags & DestinationPresent) != 0) { if (at + 6 > d.Length) return null; destination = d.Slice(at, 6).ToArray(); at += 6; }
        byte unknown = 0;
        if ((flags & DestinationOptions) != 0 && !SkipOptions(d, ref at, ref unknown)) return null;
        if ((flags & DataOptions) != 0 && !SkipOptions(d, ref at, ref unknown)) return null;
        return new ScMessage((ScFunction)d[0], BinaryPrimitives.ReadUInt16BigEndian(d[2..]), origin, destination, data[at..]) { NotUnderstood = unknown };
    }

    private static bool SkipOptions(ReadOnlySpan<byte> d, ref int at, ref byte unknown)
    {
        while (true)
        {
            if (at >= d.Length) return false;
            var marker = d[at++];
            if ((marker & 0x20) != 0)
            {
                if (at + 2 > d.Length) return false;
                at += 2 + BinaryPrimitives.ReadUInt16BigEndian(d[at..]);
                if (at > d.Length) return false;
            }
            // Type 1 says that the message only travelled over secure paths. It is the only one in the standard.
            if ((marker & 0x40) != 0 && (marker & 0x1F) != 1 && unknown == 0) unknown = marker;
            if ((marker & 0x80) == 0) return true;
        }
    }

    /// <summary>A refusal of this message, addressed to whoever sent it.</summary>
    public ScMessage Refuse(ushort errorCode, byte marker = 0) =>
        new(ScFunction.Result, Id, null, Origin, new byte[] { (byte)Function, 1, marker, 0, 7, (byte)(errorCode >> 8), (byte)errorCode }); // 7 is the communication error class

    /// <summary>The error code if this is a refusal of <paramref name="function"/>.</summary>
    public (ushort Code, string Details)? RefusalOf(ScFunction function)
    {
        var p = Payload.Span;
        if (Function != ScFunction.Result || p.Length < 7 || p[0] != (byte)function || p[1] != 1) return null;
        return (BinaryPrimitives.ReadUInt16BigEndian(p[5..]), System.Text.Encoding.UTF8.GetString(p[7..]));
    }
}
