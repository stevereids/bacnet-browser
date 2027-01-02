using System.Collections.Concurrent;
using System.IO.BACnet;
using System.IO.BACnet.Serialize;
using System.Net;
using System.Net.Sockets;

namespace BacnetBrowser.Core;

/// <summary>
/// Everything the browser does on the network, over BACnet/IP or BACnet/SC. It knows nothing about the
/// user interface.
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
    private string _localIp = "";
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

    /// <summary>Raised when <see cref="Description"/> changes after starting, which only BACnet/SC does.</summary>
    public event Action? DescriptionChanged;

    /// <summary>
    /// Waits until messages can be sent. BACnet/IP is ready as soon as it has started, while BACnet/SC
    /// first has to be accepted by a hub.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no connection. The message says why.</exception>
    public Task ReadyAsync(CancellationToken ct = default) =>
        Client.Transport is ScTransport sc ? sc.WaitUntilConnectedAsync(ct) : Task.CompletedTask;

    private BacnetClient Client => _client ?? throw new InvalidOperationException("The BACnet session is not running.");

    // ---- start and stop ----

    public void Start()
    {
        if (_settings.Validate() is { } problem) throw new InvalidOperationException(problem);

        if (_settings.SecureConnect)
        {
            var transport = new ScTransport(_settings);
            transport.StateChanged += text => { Description = text; DescriptionChanged?.Invoke(); };
            Description = "BACnet/SC, connecting...";
            Open(transport);
            return;
        }

        var ip = _settings.Interface.Length > 0
            ? _settings.Interface
            : BrowserSettings.LocalAddresses().FirstOrDefault() ?? throw new InvalidOperationException("No network adapter was found.");
        if (!BrowserSettings.LocalAddresses().Contains(ip))
            throw new InvalidOperationException($"This computer no longer has the address {ip}. Choose another interface in Settings.");

        _localIp = ip;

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
    public Task ReadDetailsAsync(DeviceInfo device, IReadOnlyList<BacnetObjectId> objects, Action<BacnetObjectId, string> found, CancellationToken ct = default)
    {
        var property = (uint)_settings.DefaultProperty;
        return ReadManyAsync(device, objects, _ => [property],
            (id, values) => { if (values.TryGetValue(property, out var v)) found(id, ValueText.Format(id.type, property, [.. v])); }, ct);
    }

    /// <summary>
    /// Reads chosen properties from many objects, several objects per request where the device allows it.
    /// Properties an object does not have are left out of its results.
    /// </summary>
    /// <param name="arrayIndexes">For array properties, the one entry to read instead of the whole array.</param>
    public async Task ReadManyAsync(DeviceInfo device, IReadOnlyList<BacnetObjectId> objects, Func<BacnetObjectTypes, uint[]> properties,
        Action<BacnetObjectId, IReadOnlyDictionary<uint, IList<BacnetValue>>> found, CancellationToken ct = default,
        IReadOnlyDictionary<uint, uint>? arrayIndexes = null)
    {
        uint Index(uint property) => arrayIndexes?.TryGetValue(property, out var index) == true ? index : All;
        var size = 10; // objects per request; 0 means the device only manages one property at a time
        for (var i = 0; i < objects.Count;)
        {
            var batch = objects.Skip(i).Take(Math.Max(size, 1)).ToList();
            var results = batch.ToDictionary(o => o, _ => new Dictionary<uint, IList<BacnetValue>>());
            if (size > 0)
            {
                try
                {
                    var specs = batch.Select(o => new BacnetReadAccessSpecification(o,
                        [.. properties(o.type).Select(p => new BacnetPropertyReference(p, Index(p)))])).ToList();
                    foreach (var r in await ReadMultipleAsync(device, specs, ct).ConfigureAwait(false))
                        foreach (var v in r.values)
                            if (results.TryGetValue(r.objectIdentifier, out var found1)) Keep(found1, v.property.propertyIdentifier, v.value);
                }
                catch (BacnetRequestException e) when (!e.TimedOut)
                {
                    size /= 2; // the reply was probably too big, so ask for less
                    continue;
                }
            }
            else
            {
                foreach (var p in properties(batch[0].type))
                {
                    try { Keep(results[batch[0]], p, await ReadAsync(device, batch[0], (BacnetPropertyIds)p, Index(p), ct).ConfigureAwait(false)); }
                    catch (BacnetRequestException e) when (!e.TimedOut) { /* the object does not have it */ }
                }
            }
            foreach (var o in batch) found(o, results[o]);
            i += batch.Count;
        }

        static void Keep(Dictionary<uint, IList<BacnetValue>> into, uint property, IList<BacnetValue> values)
        {
            if (values.Count > 0 && !IsError(values)) into[property] = values;
        }
    }

    // ---- trend logs ----

    /// <summary>Uploads the whole buffer of a Trend Log or Trend Log Multiple, oldest record first.</summary>
    public async Task<TrendLogData> ReadTrendLogAsync(DeviceInfo device, BacnetObjectId id, string title, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var multiple = id.type == BacnetObjectTypes.OBJECT_TREND_LOG_MULTIPLE;
        var columns = await LogColumnsAsync(device, id, multiple, ct).ConfigureAwait(false);
        var count = Convert.ToInt64((await ReadAsync(device, id, BacnetPropertyIds.PROP_RECORD_COUNT, All, ct).ConfigureAwait(false))[0].Value);
        var before = await TotalAsync().ConfigureAwait(false);

        // Newest first. If the log is full and gains records meanwhile, everything moves down a place, so
        // working backwards re-reads a few records where working forwards would miss some.
        var chunks = new List<List<byte[]>>();
        long size = 100, high = count;
        while (high > 0)
        {
            size = Math.Min(size, high);
            List<byte[]> records;
            try
            {
                var reply = await RunAsync(device, ct, () => Client.ReadRangeAsync(device.Address, id, (uint)(high - size + 1), (uint)size, cancellationToken: ct)).ConfigureAwait(false);
                records = LogBufferDecoder.Split(reply.Range);
            }
            catch (BacnetRequestException e) when (!e.TimedOut && size > 1)
            {
                size = Math.Max(1, size / 2);
                continue;
            }
            catch (FormatException) { throw new BacnetRequestException("The trend log data could not be decoded.", false); }
            if (records.Count == 0) throw new BacnetRequestException("The device returned no trend log records.", false);
            if (records.Count < size)
            {
                size = records.Count; // all that fits in one reply, so ask for that many from now on
                continue;
            }
            chunks.Add(records);
            high -= size;
            progress?.Report($"Uploading trend log: {count - high} of {count} records");
        }

        var added = before is null || chunks.Count < 2 ? 0 : await TotalAsync().ConfigureAwait(false) - before ?? 0;
        var all = new List<byte[]>();
        for (var i = chunks.Count - 1; i >= 0; i--)
        {
            var chunk = chunks[i];
            all.AddRange(chunk.Skip(added == 0 ? 0 : Overlap(all, chunk)));
        }

        try
        {
            return new TrendLogData(title, columns, [.. all.Select((r, i) => LogBufferDecoder.Decode(r, i + 1, multiple, columns.Count))]);
        }
        catch (FormatException) { throw new BacnetRequestException("The trend log data could not be decoded.", false); }

        async Task<long?> TotalAsync()
        {
            try { return Convert.ToInt64((await ReadAsync(device, id, BacnetPropertyIds.PROP_TOTAL_RECORD_COUNT, All, ct).ConfigureAwait(false))[0].Value); }
            catch (BacnetRequestException e) when (!e.TimedOut) { return null; }
        }
    }

    /// <summary>How many records at the start of <paramref name="next"/> repeat the end of <paramref name="all"/>.</summary>
    private static int Overlap(List<byte[]> all, List<byte[]> next)
    {
        for (var n = Math.Min(all.Count, next.Count); n > 0; n--)
            if (Enumerable.Range(0, n).All(i => all[all.Count - n + i].AsSpan().SequenceEqual(next[i]))) return n;
        return 0;
    }

    /// <summary>What the log records, for the column headings.</summary>
    private async Task<IReadOnlyList<string>> LogColumnsAsync(DeviceInfo device, BacnetObjectId id, bool multiple, CancellationToken ct)
    {
        try
        {
            var values = await ReadAsync(device, id, BacnetPropertyIds.PROP_LOG_DEVICE_OBJECT_PROPERTY, All, ct).ConfigureAwait(false);
            var names = values.Select(v => v.Value).OfType<BacnetDeviceObjectPropertyReference>().Select(r =>
                ValueText.ObjectName(r.objectIdentifier) + (r.propertyIdentifier == BacnetPropertyIds.PROP_PRESENT_VALUE ? "" : $" {ValueText.PropertyName((uint)r.propertyIdentifier)}")).ToList();
            if (names.Count > 0 && (multiple || names.Count == 1)) return names;
        }
        catch (BacnetRequestException e) when (!e.TimedOut) { }
        if (!multiple) return ["Value"];
        // Without the references, count the points by asking for the array's length.
        try
        {
            var size = Convert.ToInt32((await ReadAsync(device, id, BacnetPropertyIds.PROP_LOG_DEVICE_OBJECT_PROPERTY, 0, ct).ConfigureAwait(false))[0].Value);
            return [.. Enumerable.Range(1, Math.Clamp(size, 1, 1000)).Select(i => $"Value {i}")];
        }
        catch (BacnetRequestException e) when (!e.TimedOut) { return ["Value 1"]; }
    }

    // ---- BBMD ----

    public BbmdClient? CreateBbmdClient() => _settings.SecureConnect ? null : new(_localIp, _settings.ApduTimeout);

    // ---- time ----

    /// <summary>
    /// Sends this computer's time to one device. BACnet has no acknowledgement for this, so the device's
    /// clock is read afterwards. Returns that clock, or null if it could not be read.
    /// </summary>
    public async Task<string?> SynchroniseTimeAsync(DeviceInfo device, bool utc, CancellationToken ct = default)
    {
        await RunAsync(device, ct, () =>
        {
            Client.SynchronizeTime(device.Address, utc ? DateTime.UtcNow : DateTime.Now);
            return Task.FromResult(true);
        }).ConfigureAwait(false);
        await Task.Delay(500, ct).ConfigureAwait(false);
        try
        {
            var date = await ReadAsync(device, device.ObjectId, BacnetPropertyIds.PROP_LOCAL_DATE, All, ct).ConfigureAwait(false);
            var time = await ReadAsync(device, device.ObjectId, BacnetPropertyIds.PROP_LOCAL_TIME, All, ct).ConfigureAwait(false);
            return $"{ValueText.Format(BacnetObjectTypes.OBJECT_DEVICE, 56, [.. date])} {ValueText.Format(BacnetObjectTypes.OBJECT_DEVICE, 57, [.. time])}";
        }
        catch (BacnetRequestException) { return null; }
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
            // Anything the user's own names file lists for this vendor is worth asking for too.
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

    // ---- raw access ----

    /// <summary>A property exactly as the device encodes it. Arrays are read entry by entry if that is all the device can do.</summary>
    internal async Task<byte[]> ReadRawAsync(DeviceInfo device, BacnetObjectId id, uint property, bool array, CancellationToken ct = default)
    {
        try { return await ReadRawAsync(device, id, property, All, ct).ConfigureAwait(false); }
        catch (BacnetRequestException e) when (array && !e.TimedOut && e.Message.StartsWith("abort", StringComparison.OrdinalIgnoreCase)) { /* too big for one reply */ }

        var size = new TagReader(await ReadRawAsync(device, id, property, 0u, ct).ConfigureAwait(false));
        var count = Basic.Unsigned(size.Take(size.Header()));
        var all = new List<byte>();
        for (uint i = 1; i <= count; i++) all.AddRange(await ReadRawAsync(device, id, property, i, ct).ConfigureAwait(false));
        return [.. all];
    }

    private async Task<byte[]> ReadRawAsync(DeviceInfo device, BacnetObjectId id, uint property, uint index, CancellationToken ct)
    {
        var reply = await RequestAsync(device, BacnetConfirmedServices.SERVICE_CONFIRMED_READ_PROPERTY, id, property, index, null, ct).ConfigureAwait(false);
        try
        {
            // object [0], property [1], optional index [2], then the value inside tag [3]
            var reader = new TagReader(reply ?? []);
            while (!reader.IsOpening(3)) reader.Skip();
            reader.Open(3);
            var from = reader.Position;
            while (!reader.IsClosing(3)) reader.Skip();
            return reader.Slice(from);
        }
        catch (FormatException) { throw new BacnetRequestException("The reply could not be decoded.", false); }
    }

    /// <summary>Writes an already encoded value to a property, or to one entry of an array.</summary>
    internal Task WriteRawAsync(DeviceInfo device, BacnetObjectId id, uint property, uint? index, byte[] value, CancellationToken ct = default) =>
        RequestAsync(device, BacnetConfirmedServices.SERVICE_CONFIRMED_WRITE_PROPERTY, id, property, index ?? All, value, ct);

    /// <summary>The largest encoded value that fits in one write to this device. Requests are not sent in segments.</summary>
    internal static int MaxWrite(DeviceInfo device) => (int)Math.Min(device.MaxApdu, 1476) - 24;

    // The library has calls like this, but they cut the property number down to one byte, so a request
    // for property 371 would reach property 115 instead.
    private Task<byte[]?> RequestAsync(DeviceInfo device, BacnetConfirmedServices service, BacnetObjectId id, uint property, uint index, byte[]? value, CancellationToken ct) =>
        RunAsync<byte[]?>(device, ct, async () =>
        {
            var invokeId = (byte)Interlocked.Increment(ref NextInvokeId(Client));
            var buffer = Client.GetEncodeBuffer(Client.Transport.HeaderLength);
            NPDU.Encode(buffer, BacnetNpduControls.PriorityNormalMessage | BacnetNpduControls.ExpectingReply, device.Address.RoutedSource, device.Address.RoutedDestination);
            APDU.EncodeConfirmedServiceRequest(buffer, BacnetPduTypes.PDU_TYPE_CONFIRMED_SERVICE_REQUEST | BacnetPduTypes.SEGMENTED_RESPONSE_ACCEPTED,
                service, Client.MaxSegments, Client.Transport.MaxAdpuLength, invokeId);
            var body = new TagWriter();
            body.Primitive(12, 0, Basic.ObjectId($"{(uint)id.type}:{id.instance}"));
            body.Primitive(9, 1, Basic.Unsigned(property));
            if (index != All) body.Primitive(2, 2, Basic.Unsigned(index));
            var bytes = body.ToArray();
            buffer.Add(bytes, bytes.Length);
            if (value is not null)
            {
                buffer.Add(0x3E);
                buffer.Add(value, value.Length);
                buffer.Add(0x3F);
            }
            if (buffer.result != EncodeResult.Good) throw new InvalidOperationException("The value is too large to send.");

            using var request = new BacnetAsyncResult(Client, device.Address, invokeId, buffer.buffer, buffer.offset - Client.Transport.HeaderLength, true, Client.TransmitTimeout);
            for (var attempt = 0; attempt < Client.Retries; attempt++)
            {
                request.Resend();
                if (!await request.GetResultOrTimeout(Client.Timeout, ct).ConfigureAwait(false)) continue;
                return request.Error is { } error ? throw error : (byte[]?)request.Result;
            }
            throw new TimeoutException();
        });

    // Replies are matched by this number alone, so these requests have to share the library's own counter.
    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = "_invokeId")]
    private static extern ref int NextInvokeId(BacnetClient client);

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
