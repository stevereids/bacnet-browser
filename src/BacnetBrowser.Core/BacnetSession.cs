using System.Collections.Concurrent;
using System.IO.BACnet;
using System.IO.BACnet.Serialize;
using System.Net;
using System.Net.Sockets;

namespace BacnetBrowser.Core;

/// <summary>
/// Everything the browser does on the network. It knows nothing about the user interface, and only the
/// transport it opens is specific to BACnet/IP, so BACnet/SC can be added as another IBacnetTransport.
/// Events are raised on background threads.
/// </summary>
public sealed class BacnetSession : IDisposable
{
    private const uint All = ASN1.BACNET_ARRAY_ALL;

    private readonly BrowserSettings _settings;
    private readonly PropertyNames _names;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    private readonly object _registration = new();
    private BacnetClient? _client;
    private Timer? _reRegister;

    public BacnetSession(BrowserSettings settings, PropertyNames? names = null)
    {
        _settings = settings.Clone();
        _names = names ?? new PropertyNames();
    }

    public event Action<DeviceInfo>? DeviceFound;
    public event Action<ushort>? NetworkFound;

    /// <summary>One-line description of how the session is connected.</summary>
    public string Description { get; private set; } = "Not connected";

    private BacnetClient Client => _client ?? throw new InvalidOperationException("The BACnet session is not running.");

    // ---- start and stop ----

    public void Start()
    {
        if (_settings.Validate() is { } problem) throw new InvalidOperationException(problem);

        var ip = _settings.Interface.Length > 0
            ? _settings.Interface
            : BrowserSettings.LocalAddresses().FirstOrDefault() ?? throw new InvalidOperationException("No network adapter was found.");
        if (!BrowserSettings.LocalAddresses().Contains(ip))
            throw new InvalidOperationException($"This computer no longer has the address {ip}. Choose another interface in Settings.");

        if (_settings.UseForeignDevice)
        {
            try { Open(BrowserIpTransport.OwnPortOnly(_settings, ip)); }
            catch (SocketException) when (_settings.Port != 0)
            {
                throw new InvalidOperationException($"Port {_settings.Port} is in use by another program. Set Port to 0 in Settings to use any free port.");
            }
            Description = $"{ip}, foreign device of {_settings.ForeignDevice}:{_settings.BbmdPort}";
            Register();
            // Renew at half the lifetime so that one lost packet does not drop the registration.
            var period = TimeSpan.FromSeconds(_settings.Ttl / 2.0);
            _reRegister = new Timer(_ => Register(), null, period, period);
            return;
        }

        try
        {
            Open(BrowserIpTransport.WithBroadcasts(_settings, ip));
            Description = $"{ip}, local broadcast on port {_settings.BroadcastPort}";
        }
        catch (SocketException) when (_settings.Port != 0)
        {
            throw new InvalidOperationException(
                $"Port {_settings.Port} is in use by another program. Close it, or in Settings set Port to 0 and register as a foreign device.");
        }
        catch (SocketException)
        {
            // Another program has the BACnet port to itself. We can still send, and hear unicast replies.
            Open(BrowserIpTransport.OwnPortOnly(_settings, ip));
            Description = $"{ip}, port {_settings.BroadcastPort} is in use by another program: broadcast replies will be missed";
        }
    }

    private void Open(IBacnetTransport transport)
    {
        var client = new BacnetClient(transport, _settings.ApduTimeout, retries: 2)
        {
            // The library's default refuses segmented replies, which large object lists need.
            MaxSegments = BacnetMaxSegments.MAX_SEG64,
        };
        client.OnIam += HandleIam;
        client.OnIAmRouterToNetworkMessage += HandleIAmRouter;
        try { client.Start(); }
        catch { client.Dispose(); throw; }
        _client = client;
    }

    private void Register()
    {
        lock (_registration)
            _client?.RegisterAsForeignDevice(_settings.ForeignDevice, (short)_settings.Ttl, _settings.BbmdPort);
    }

    public void Dispose()
    {
        _reRegister?.Dispose();
        lock (_registration)
        {
            _client?.Dispose();
            _client = null;
        }
    }

    // ---- discovery ----

    /// <summary>Sends Who-Is, optionally for a range of device instances, and asks routers what they serve.</summary>
    public void Discover(uint? low = null, uint? high = null)
    {
        int lo = low is null ? -1 : (int)low, hi = high is null ? -1 : (int)high;
        if (_settings.UseForeignDevice)
            Client.RemoteWhoIs(_settings.ForeignDevice, _settings.BbmdPort, lo, hi);
        else
            Client.WhoIs(lo, hi);
        if (low is null) AskForRouters();
    }

    private void AskForRouters()
    {
        var buffer = Client.GetEncodeBuffer(Client.Transport.HeaderLength);
        var broadcast = Client.Transport.GetBroadcastAddress();
        // No destination network: Who-Is-Router-To-Network is a message to the local network itself.
        NPDU.Encode(buffer, BacnetNpduControls.NetworkLayerMessage, null, null, 0,
            BacnetNetworkMessageTypes.NETWORK_MESSAGE_WHO_IS_ROUTER_TO_NETWORK, 0);
        if (_settings.UseForeignDevice)
            ((BacnetIpUdpProtocolTransport)Client.Transport).SendRemoteWhois(buffer.buffer,
                new IPEndPoint(IPAddress.Parse(_settings.ForeignDevice), _settings.BbmdPort), buffer.offset);
        else
            Client.Transport.Send(buffer.buffer, Client.Transport.HeaderLength,
                buffer.offset - Client.Transport.HeaderLength, broadcast, false, 0);
    }

    private void HandleIam(BacnetClient sender, BacnetAddress adr, uint deviceId, uint maxApdu, BacnetSegmentations segmentation, ushort vendorId)
    {
        // Copy the address without the I-Am's own broadcast destination. The library would otherwise
        // send that back as our source network, and routers would drop the request.
        var address = new BacnetAddress(adr.type, adr.net, (byte[])adr.adr.Clone());
        ushort network = 0;
        if (adr.RoutedSource is { } source && source.net is not (0 or 0xFFFF))
        {
            network = source.net;
            address.RoutedSource = new BacnetAddress(source.type, source.net, (byte[])source.adr.Clone());
        }
        DeviceFound?.Invoke(new DeviceInfo(deviceId, network, address, maxApdu, segmentation, vendorId));
    }

    private void HandleIAmRouter(BacnetClient sender, BacnetAddress adr, BacnetNpduControls npdu, byte[] buffer, int offset, int length)
    {
        for (var i = 0; i + 1 < length; i += 2)
            NetworkFound?.Invoke((ushort)(buffer[offset + i] << 8 | buffer[offset + i + 1]));
    }

    // ---- reading ----

    /// <summary>The device's object list, using whichever method the device can manage.</summary>
    public async Task<IReadOnlyList<BacnetObjectId>> ReadObjectListAsync(DeviceInfo device, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var objectList = BacnetPropertyIds.PROP_OBJECT_LIST;
        try
        {
            return Ids(await ReadAsync(device, device.ObjectId, objectList, All, ct).ConfigureAwait(false));
        }
        catch (BacnetRequestException e) when (!e.TimedOut) { /* too big for one reply: go through it by index */ }

        var countValues = await ReadAsync(device, device.ObjectId, objectList, 0, ct).ConfigureAwait(false);
        var count = Convert.ToUInt32(countValues[0].Value);
        var result = new List<BacnetObjectId>();
        var useMultiple = true;
        for (uint index = 1; index <= count;)
        {
            var batch = Math.Min(useMultiple ? 20u : 1u, count - index + 1);
            if (useMultiple)
            {
                try
                {
                    var refs = Enumerable.Range((int)index, (int)batch).Select(i => new BacnetPropertyReference((uint)objectList, (uint)i)).ToList();
                    var reply = await ReadMultipleAsync(device, [new(device.ObjectId, refs)], ct).ConfigureAwait(false);
                    var ids = reply.SelectMany(r => r.values).SelectMany(v => Ids(v.value)).ToList();
                    if (ids.Count != batch) throw new BacnetRequestException("Incomplete reply", false);
                    result.AddRange(ids);
                }
                catch (BacnetRequestException e) when (!e.TimedOut)
                {
                    useMultiple = false;
                    continue;
                }
            }
            else
            {
                result.AddRange(Ids(await ReadAsync(device, device.ObjectId, objectList, index, ct).ConfigureAwait(false)));
            }
            index += batch;
            progress?.Report($"Reading object list: {result.Count} of {count}");
        }
        return result;

        static List<BacnetObjectId> Ids(IEnumerable<BacnetValue> values) =>
            values.Select(v => v.Value).OfType<BacnetObjectId>().ToList();
    }

    /// <summary>
    /// Reads the default property (normally the name) of each object, reporting each as it arrives.
    /// Objects without that property are skipped.
    /// </summary>
    public async Task ReadDetailsAsync(DeviceInfo device, IReadOnlyList<BacnetObjectId> objects, Action<BacnetObjectId, string> found, CancellationToken ct = default)
    {
        var property = (uint)_settings.DefaultProperty;
        var useMultiple = true;
        for (var i = 0; i < objects.Count;)
        {
            var batch = objects.Skip(i).Take(useMultiple ? 10 : 1).ToList();
            try
            {
                if (useMultiple)
                {
                    var specs = batch.Select(o => new BacnetReadAccessSpecification(o, [new BacnetPropertyReference(property)])).ToList();
                    foreach (var r in await ReadMultipleAsync(device, specs, ct).ConfigureAwait(false))
                        foreach (var v in r.values)
                            Report(r.objectIdentifier, v.value);
                }
                else
                {
                    Report(batch[0], await ReadAsync(device, batch[0], (BacnetPropertyIds)property, All, ct).ConfigureAwait(false));
                }
            }
            catch (BacnetRequestException e) when (!e.TimedOut)
            {
                if (useMultiple) { useMultiple = false; continue; }
            }
            i += batch.Count;
        }

        void Report(BacnetObjectId id, IList<BacnetValue> values)
        {
            if (values.Count > 0 && !IsError(values)) found(id, ValueText.Format(id.type, property, [.. values]));
        }
    }

    /// <summary>Every property of an object, with its current value.</summary>
    public async Task<IReadOnlyList<PropertyRow>> ReadPropertiesAsync(DeviceInfo device, BacnetObjectId id, CancellationToken ct = default)
    {
        List<PropertyRow> rows;
        try
        {
            var reply = await ReadMultipleAsync(device, [new(id, [new BacnetPropertyReference((uint)BacnetPropertyIds.PROP_ALL)])], ct).ConfigureAwait(false);
            rows = reply.SelectMany(r => r.values).Select(v => Row(device, id, v.property.propertyIdentifier, v.value)).ToList();
            if (rows.Count == 0) throw new BacnetRequestException("Empty reply", false);
        }
        catch (BacnetRequestException e) when (!e.TimedOut)
        {
            return Sort(await ReadOneByOneAsync(device, id, ct).ConfigureAwait(false));
        }

        // The standard leaves property-list out of "all", so ask for it separately.
        if (rows.All(r => r.Id != (uint)BacnetPropertyIds.PROP_PROPERTY_LIST))
        {
            try
            {
                var list = await ReadAsync(device, id, BacnetPropertyIds.PROP_PROPERTY_LIST, All, ct).ConfigureAwait(false);
                rows.Add(Row(device, id, (uint)BacnetPropertyIds.PROP_PROPERTY_LIST, list));
            }
            catch (BacnetRequestException) { /* older devices do not have it */ }
        }
        return Sort(rows);
    }

    private async Task<List<PropertyRow>> ReadOneByOneAsync(DeviceInfo device, BacnetObjectId id, CancellationToken ct)
    {
        var rows = new List<PropertyRow>();
        List<uint> wanted;
        var guessing = false;
        BacnetRequestException? lastError = null;
        try
        {
            var list = await ReadAsync(device, id, BacnetPropertyIds.PROP_PROPERTY_LIST, All, ct).ConfigureAwait(false);
            rows.Add(Row(device, id, (uint)BacnetPropertyIds.PROP_PROPERTY_LIST, list));
            wanted = [75, 77, 79, .. list.Where(v => v.Value is not null).Select(v => Convert.ToUInt32(v.Value))];
        }
        catch (BacnetRequestException e) when (!e.TimedOut)
        {
            // Anything the names file lists for this vendor is worth asking for too.
            wanted = [.. CommonProperties, .. _names.KnownFor(device.VendorId, id.type)];
            guessing = true;
        }

        foreach (var property in wanted.Distinct().Where(p => p != (uint)BacnetPropertyIds.PROP_PROPERTY_LIST))
        {
            try
            {
                rows.Add(Row(device, id, property, await ReadAsync(device, id, (BacnetPropertyIds)property, All, ct).ConfigureAwait(false)));
            }
            catch (BacnetRequestException e) when (!e.TimedOut)
            {
                lastError = e;
                if (!guessing) rows.Add(new PropertyRow(property, _names.Describe(device.VendorId, id.type, property), $"<{e.Message}>", [], true));
            }
        }
        return rows.Count > 0 ? rows : throw lastError!; // nothing readable at all, such as an unknown object
    }

    // Tried one at a time on devices with neither ReadPropertyMultiple nor property-list.
    private static readonly uint[] CommonProperties =
    [
        75, 77, 79, 28, 85, 111, 36, 81, 103, 117, 87, 104, 22, 31, 69, 65, 45, 59, 52, 25, 113, 17, 35, 0, 72, 130, // values and alarms
        110, 74, 46, 4, 66, 84, 6, 40, 16, 15, 118, // multi-state and binary
        112, 121, 120, 70, 44, 12, 98, 139, 97, 96, 62, 107, 11, 73, 57, 56, 119, 24, 155, // device
        86, 1, 102, 32, 38, 123, 174, 54, 88, 23, // notification class, schedule, calendar
        133, 132, 134, 126, 144, 141, 145, 142, 143, 131, // trend log
        60, 19, 108, 109, 2, 93, 94, 49, 50, 26, 27, 61, 68, 14, // loop
        42, 41, 43, 63, 13, 99, 208, 209, 210, 211, // file and structured view
    ];

    private PropertyRow Row(DeviceInfo device, BacnetObjectId id, uint property, IList<BacnetValue> values)
    {
        var error = IsError(values);
        var text = ValueText.Format(id.type, property, [.. values]);
        return new PropertyRow(property, _names.Describe(device.VendorId, id.type, property), error ? $"<{text}>" : text, [.. values], error);
    }

    private static bool IsError(IList<BacnetValue> values) =>
        values.Count == 1 && values[0].Tag == BacnetApplicationTags.BACNET_APPLICATION_TAG_ERROR;

    /// <summary>Identifier, name and type first, then the order the device gave them in.</summary>
    private static List<PropertyRow> Sort(IEnumerable<PropertyRow> rows) =>
        rows.OrderBy(r => r.Id switch { 75 => 0, 77 => 1, 79 => 2, 85 => 3, _ => 4 }).ToList();

    // ---- writing ----

    /// <summary>Writes one value. No index writes the whole property; no priority leaves it to the device.</summary>
    public Task WriteAsync(DeviceInfo device, BacnetObjectId id, uint property, BacnetValue value, byte? priority, uint? index, CancellationToken ct = default) =>
        RunAsync(device, ct, async () =>
        {
            await Client.WritePropertyAsync(device.Address, id, (BacnetPropertyIds)property, [value],
                priority: priority, arrayIndex: index ?? All, cancellationToken: ct).ConfigureAwait(false);
            return true;
        });

    // ---- plumbing ----

    private Task<IList<BacnetValue>> ReadAsync(DeviceInfo device, BacnetObjectId id, BacnetPropertyIds property, uint index, CancellationToken ct) =>
        RunAsync(device, ct, () => Client.ReadPropertyAsync(device.Address, id, property, arrayIndex: index, cancellationToken: ct));

    private Task<IList<BacnetReadAccessResult>> ReadMultipleAsync(DeviceInfo device, IList<BacnetReadAccessSpecification> specs, CancellationToken ct) =>
        RunAsync(device, ct, () => Client.ReadPropertyMultipleAsync(device.Address, specs, cancellationToken: ct));

    /// <summary>
    /// Runs one request. Each device gets one request at a time, which small MS/TP controllers need,
    /// while different devices are still read side by side.
    /// </summary>
    private async Task<T> RunAsync<T>(DeviceInfo device, CancellationToken ct, Func<Task<T>> request)
    {
        var gate = _gates.GetOrAdd(device.Address.FullHashString(), _ => new SemaphoreSlim(1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await request().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not (OperationCanceledException or InvalidOperationException or BacnetRequestException))
        {
            // The library reports refusals as plain exceptions, so the message is all there is to go on.
            var refused = e.Message.Contains("from device", StringComparison.Ordinal) || e.Message == "Decode";
            throw new BacnetRequestException(refused ? Tidy(e.Message) : "The device did not answer.", !refused);
        }
        finally
        {
            gate.Release();
        }
    }

    // "Error from device: ERROR_CLASS_PROPERTY - ERROR_CODE_WRITE_ACCESS_DENIED" -> "property: write access denied"
    private static string Tidy(string message)
    {
        if (message == "Decode") return "The reply could not be decoded.";
        return message
            .Replace("Error from device: ", "").Replace("from device, reason: ", "")
            .Replace("ERROR_CLASS_", "").Replace("ERROR_CODE_", "").Replace(" - ", ": ")
            .Replace('_', ' ').ToLowerInvariant();
    }
}
