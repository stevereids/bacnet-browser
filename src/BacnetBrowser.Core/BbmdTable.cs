using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;

namespace BacnetBrowser.Core;

/// <summary>One entry of a BBMD's Broadcast Distribution Table.</summary>
public sealed record BdtEntry(string Address, int Port, string Mask)
{
    /// <summary>The usual mask: broadcasts go to the other BBMD, which passes them on to its own subnet.</summary>
    public const string TwoHopMask = "255.255.255.255";

    public override string ToString() => $"{Address}:{Port}" + (Mask == TwoHopMask ? "" : $" mask {Mask}");
}

/// <summary>
/// Reads and writes Broadcast Distribution Tables with the BACnet/IP management messages of ASHRAE 135
/// Annex J. Uses its own socket, because the library discards the replies.
/// </summary>
public sealed class BbmdClient(string localIp, int timeout)
{
    private const byte Result = 0x00, WriteBdt = 0x01, ReadBdt = 0x02, ReadBdtAck = 0x03;
    private const int EntrySize = 10;

    /// <summary>The most entries that fit in one ordinary network packet.</summary>
    public const int MaxEntries = (1472 - 4) / EntrySize;

    public async Task<IReadOnlyList<BdtEntry>> ReadAsync(IPEndPoint bbmd, CancellationToken ct = default)
    {
        var (function, data) = await RequestAsync(bbmd, ReadBdt, [], ReadBdtAck, ct).ConfigureAwait(false);
        if (function == Result) throw new BacnetRequestException($"{bbmd} refused to give its table. It is probably not a BBMD.", false);
        if (data.Length % EntrySize != 0) throw new BacnetRequestException("The table could not be decoded.", false);
        return [.. data.Chunk(EntrySize).Select(e =>
            new BdtEntry(new IPAddress(e.AsSpan(0, 4)).ToString(), e[4] << 8 | e[5], new IPAddress(e.AsSpan(6, 4)).ToString()))];
    }

    /// <summary>Replaces the whole table.</summary>
    public async Task WriteAsync(IPEndPoint bbmd, IReadOnlyList<BdtEntry> entries, CancellationToken ct = default)
    {
        byte[] body = [.. entries.SelectMany(e => (byte[])
        [
            .. IPAddress.Parse(e.Address).GetAddressBytes(), (byte)(e.Port >> 8), (byte)e.Port, .. IPAddress.Parse(e.Mask).GetAddressBytes(),
        ])];
        var (_, data) = await RequestAsync(bbmd, WriteBdt, body, Result, ct).ConfigureAwait(false);
        if (data.Length < 2 || data[0] != 0 || data[1] != 0)
            throw new BacnetRequestException(
                $"{bbmd} refused the new table. Newer devices often only accept changes through their Network Port object or their own configuration tool.", false);
    }

    private async Task<(byte Function, byte[] Data)> RequestAsync(IPEndPoint bbmd, byte function, byte[] body, byte reply, CancellationToken ct)
    {
        var length = body.Length + 4;
        byte[] message = [0x81, function, (byte)(length >> 8), (byte)length, .. body];
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Parse(localIp), 0));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(timeout);
            try
            {
                await socket.SendAsync(message, bbmd, wait.Token).ConfigureAwait(false);
                while (true)
                {
                    var received = await socket.ReceiveAsync(wait.Token).ConfigureAwait(false);
                    var b = received.Buffer;
                    if (!received.RemoteEndPoint.Equals(bbmd) || b.Length < 4 || b[0] != 0x81 || (b[1] != reply && b[1] != Result)) continue;
                    if ((b[2] << 8 | b[3]) != b.Length) continue;
                    return (b[1], b[4..]);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* no reply yet: send it once more */ }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused)
            {
                throw new BacnetRequestException($"Nothing is listening at {bbmd}.", true);
            }
        }
        throw new BacnetRequestException($"{bbmd} did not answer. It may not be a BBMD.", true);
    }
}

/// <summary>An editable row of the table.</summary>
public sealed class BdtRow : Observable
{
    private string _address = "", _port = "47808", _mask = BdtEntry.TwoHopMask;

    public string Address { get => _address; set => Set(ref _address, value); }
    public string Port { get => _port; set => Set(ref _port, value); }
    public string Mask { get => _mask; set => Set(ref _mask, value); }
}

/// <summary>State and rules behind the BBMD table window.</summary>
public sealed class BdtEditor(BbmdClient client)
{
    private IPEndPoint? _source;
    private IReadOnlyList<BdtEntry> _original = [];

    public ObservableCollection<BdtRow> Rows { get; } = [];

    /// <summary>Nothing can be written until a table has been read, so a failed read cannot wipe one.</summary>
    public bool CanWrite => _source is not null;

    /// <exception cref="FormatException">The address is not usable.</exception>
    public static IPEndPoint ParseAddress(string text)
    {
        var parts = text.Trim().Split(':');
        var port = 47808;
        if (parts.Length > 2 || !IsIPv4(parts[0]) || (parts.Length == 2 && !(int.TryParse(parts[1], out port) && port is > 0 and <= 65535)))
            throw new FormatException("Enter the BBMD as an IP address, with :port if it is not 47808.");
        return new IPEndPoint(IPAddress.Parse(parts[0]), port);
    }

    public async Task ReadAsync(string address, CancellationToken ct = default)
    {
        var bbmd = ParseAddress(address);
        _source = null;
        Rows.Clear();
        _original = await client.ReadAsync(bbmd, ct);
        foreach (var e in _original) Rows.Add(new BdtRow { Address = e.Address, Port = e.Port.ToString(), Mask = e.Mask });
        _source = bbmd;
    }

    /// <summary>The rows as entries, ready to write.</summary>
    /// <exception cref="FormatException">A row is not usable.</exception>
    public IReadOnlyList<BdtEntry> Check()
    {
        var entries = new List<BdtEntry>();
        for (var i = 0; i < Rows.Count; i++)
        {
            string address = Rows[i].Address.Trim(), mask = Rows[i].Mask.Trim();
            if (!IsIPv4(address) || address is "0.0.0.0" or "255.255.255.255") throw new FormatException($"Row {i + 1}: enter the BBMD's IP address.");
            if (!int.TryParse(Rows[i].Port, out var port) || port is < 1 or > 65535) throw new FormatException($"Row {i + 1}: the port must be between 1 and 65535.");
            if (!IsMask(mask)) throw new FormatException($"Row {i + 1}: the mask must be a subnet mask. {BdtEntry.TwoHopMask} is usual.");
            var entry = new BdtEntry(address, port, mask);
            if (entries.Any(e => e.Address == entry.Address && e.Port == entry.Port)) throw new FormatException($"Row {i + 1}: {entry.Address}:{port} is already in the table.");
            entries.Add(entry);
        }
        if (entries.Count > BbmdClient.MaxEntries) throw new FormatException($"The table can have at most {BbmdClient.MaxEntries} entries.");
        return entries;
    }

    /// <summary>What writing these entries would change, for the person to confirm. Empty if nothing.</summary>
    public string Changes(IReadOnlyList<BdtEntry> entries)
    {
        var lines = new List<string>();
        lines.AddRange(entries.Except(_original).Select(e => $"Add {e}"));
        lines.AddRange(_original.Except(entries).Select(e => $"Remove {e}"));
        if (lines.Count == 0 && !entries.SequenceEqual(_original)) lines.Add("Change the order of the entries");
        return string.Join('\n', lines);
    }

    /// <summary>A warning about the entries, or null.</summary>
    public string? Warning(IReadOnlyList<BdtEntry> entries)
    {
        if (entries.Count == 0) return "The table will be empty, so this BBMD will stop passing broadcasts to other networks.";
        return entries.Any(e => e.Address == _source?.Address.ToString()) ? null
            : $"The BBMD's own address, {_source?.Address}, is not in the table. BBMDs normally list themselves.";
    }

    /// <summary>Writes the entries, then reads the table back. Returns true if the device now holds what was sent.</summary>
    public async Task<bool> WriteAsync(IReadOnlyList<BdtEntry> entries, CancellationToken ct = default)
    {
        var bbmd = _source ?? throw new InvalidOperationException("Read the table first.");
        await client.WriteAsync(bbmd, entries, ct);
        await ReadAsync(bbmd.ToString(), ct);
        return _original.ToHashSet().SetEquals(entries);
    }

    private static bool IsIPv4(string text) =>
        text.Split('.') is { Length: 4 } parts && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit) && (p.Length == 1 || p[0] != '0') && int.Parse(p) <= 255);

    private static bool IsMask(string text)
    {
        if (!IsIPv4(text)) return false;
        var bits = IPAddress.Parse(text).GetAddressBytes().Aggregate(0u, (n, b) => n << 8 | b);
        return bits != 0 && (~bits & (~bits + 1)) == 0; // ones, then zeros
    }
}
