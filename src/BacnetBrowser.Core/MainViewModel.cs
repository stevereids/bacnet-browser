using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO.BACnet;
using System.Runtime.CompilerServices;

namespace BacnetBrowser.Core;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public enum NodeKind { Network, Device, Object }

/// <summary>One item in the left-hand tree.</summary>
public sealed class TreeNode(NodeKind kind, string label, string badge, long sortKey) : Observable
{
    private readonly string _label = label;
    private string _title = label;
    private bool _isExpanded;
    private ObjectStatus _status;

    public NodeKind Kind { get; } = kind;
    public string Badge { get; } = badge;
    public long SortKey { get; } = sortKey;
    public string Title { get => _title; private set => Set(ref _title, value); }
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }
    public ObjectStatus Status { get => _status; set => Set(ref _status, value); }
    public ObservableCollection<TreeNode> Children { get; } = [];

    public DeviceInfo? Device { get; set; }
    public BacnetObjectId ObjectId { get; init; }

    /// <summary>Shows a detail, normally the object's name, after the label.</summary>
    public void SetDetail(string detail) => Title = $"{_label} {detail}";
}

/// <summary>
/// State and actions behind the main window. Has no reference to the UI toolkit. Create it and call it
/// on the UI thread; <paramref name="post"/> is how it gets back there from network threads.
/// </summary>
public sealed class MainViewModel(BrowserSettings settings, PropertyNames names, Action<Action> post) : Observable, IDisposable
{
    private readonly SemaphoreSlim _nameReads = new(8);
    private BacnetSession? _session;
    private CancellationTokenSource _sessionCts = new();
    private CancellationTokenSource _propertiesCts = new();
    private TreeNode? _shown;
    private bool _exporting;
    private int _replies;
    private bool _routersAnswered;
    private string _connection = "Not connected", _selection = "", _status = "", _header = "";
    private PropertyRow? _selectedRow;

    public BrowserSettings Settings { get; private set; } = settings;
    public ObservableCollection<TreeNode> Networks { get; } = [];
    public ObservableCollection<PropertyRow> Properties { get; } = [];
    public PropertyRow? SelectedRow { get => _selectedRow; set => Set(ref _selectedRow, value); }

    public string Connection { get => _connection; private set => Set(ref _connection, value); }
    public string Selection { get => _selection; private set => Set(ref _selection, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Header { get => _header; private set => Set(ref _header, value); }

    public void Notify(string message) => Status = message;

    // ---- connection and discovery ----

    /// <summary>Starts, or restarts, the BACnet session with the current settings and clears the tree.</summary>
    public bool Connect()
    {
        Disconnect();
        var session = new BacnetSession(Settings, names);
        session.DeviceFound += d => post(() => { if (_session == session) { _replies++; AddDevice(d); } });
        session.NetworkFound += n => post(() => { if (_session == session) { _routersAnswered = true; NetworkNode(n); } });
        session.DescriptionChanged += () => post(() => { if (_session == session) Connection = session.Description; });
        try
        {
            session.Start();
        }
        catch (Exception e)
        {
            session.Dispose();
            Connection = "Not connected";
            Status = e.Message;
            return false;
        }
        _session = session;
        Connection = session.Description;
        Status = names.Summary;
        return true;
    }

    private void Disconnect()
    {
        _sessionCts.Cancel();
        _sessionCts = new CancellationTokenSource();
        _propertiesCts.Cancel();
        _session?.Dispose();
        _session = null;
        _shown = null;
        Networks.Clear();
        Properties.Clear();
        Header = Selection = "";
    }

    public bool ApplySettings(BrowserSettings settings)
    {
        Settings = settings;
        return Connect();
    }

    /// <summary>Raised when a search found nothing, with advice that suits the current settings.</summary>
    public event Action<DiscoveryAdvice, uint?>? NothingFound;

    private void Advise(uint? instance, string? problem = null) =>
        NothingFound?.Invoke(DiscoveryAdvice.For(Settings, BrowserSettings.LocalAddresses(), Connection, instance, _routersAnswered, problem), instance);

    /// <summary>Sends Who-Is for every device, or for a single device instance.</summary>
    public async Task DiscoverAsync(uint? instance = null)
    {
        (_replies, _routersAnswered) = (0, false);
        if (_session is null && !Connect())
        {
            Advise(instance, Status);
            return;
        }
        var session = _session!;
        var ct = _sessionCts.Token;
        try
        {
            if (Settings.SecureConnect) Status = "Waiting for the BACnet/SC hub...";
            try { await session.ReadyAsync(ct); }
            catch (InvalidOperationException e)
            {
                Status = e.Message;
                Advise(instance, e.Message);
                return;
            }
            session.Discover(instance, instance);
            Status = instance is null ? "Who-Is sent" : $"Who-Is sent for device {instance}";
            // Long enough for a reply to come back through a BBMD and a router.
            await Task.Delay(3000, ct);
            var devices = Networks.SelectMany(n => n.Children).ToList();
            if (instance is { } wanted)
                Status = devices.Any(d => d.Device!.Instance == wanted) ? $"Device {wanted} found" : $"Device {wanted} did not answer";
            else if (devices.Count > 0)
                Status = $"{devices.Count} device{(devices.Count == 1 ? "" : "s")} found";
            else
                Status = Settings.SecureConnect ? "No devices answered through the BACnet/SC hub."
                    : Settings.UseForeignDevice
                    ? $"No devices answered. Check that the BBMD at {Settings.ForeignDevice} accepts foreign devices."
                    : "No devices answered. Check the interface in Settings.";
            // Judged on this search alone: devices still listed from an earlier one may have gone.
            if (_replies == 0) Advise(instance);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Status = e.Message; }
    }

    private TreeNode NetworkNode(ushort network)
    {
        if (Networks.FirstOrDefault(n => n.SortKey == network) is { } existing) return existing;
        var node = new TreeNode(NodeKind.Network, network == 0 ? "Local Network" : $"Network {network}", "NET", network) { IsExpanded = true };
        Insert(Networks, node);
        return node;
    }

    private void AddDevice(DeviceInfo device)
    {
        var parent = NetworkNode(device.Network);
        // Two devices wrongly sharing an instance number are both shown, because finding them matters.
        var address = device.Address.FullHashString();
        if (parent.Children.Any(d => d.SortKey == device.Instance && d.Device!.Address.FullHashString() == address)) return;
        var node = new TreeNode(NodeKind.Device, $"Device {device.Instance}", "DEV", device.Instance) { Device = device, ObjectId = device.ObjectId };
        Insert(parent.Children, node);
        _ = ReadDeviceNameAsync(node, _session!, _sessionCts.Token);
    }

    private async Task ReadDeviceNameAsync(TreeNode node, BacnetSession session, CancellationToken ct)
    {
        try
        {
            await _nameReads.WaitAsync(ct);
            try { await session.ReadDetailsAsync(node.Device!, [node.ObjectId], (_, text) => post(() => node.SetDetail(text)), ct); }
            finally { _nameReads.Release(); }
        }
        catch (Exception) { /* the device still appears, just without a name */ }
    }

    private static void Insert(ObservableCollection<TreeNode> list, TreeNode node)
    {
        var i = 0;
        while (i < list.Count && list[i].SortKey <= node.SortKey) i++;
        list.Insert(i, node);
    }

    // ---- drilling down ----

    /// <summary>What a double-click does: a device lists its objects, an object shows its properties.</summary>
    public Task OpenAsync(TreeNode node, bool reload = false) => node.Kind switch
    {
        NodeKind.Device when reload || node.Children.Count == 0 => LoadObjectsAsync(node),
        NodeKind.Object => LoadPropertiesAsync(node),
        _ => Task.CompletedTask,
    };

    private async Task LoadObjectsAsync(TreeNode node)
    {
        if (_session is not { } session) return;
        var ct = _sessionCts.Token;
        var device = node.Device!;
        Status = $"Reading objects of device {device.Instance}...";
        try
        {
            var objects = await session.ReadObjectListAsync(device,
                new Progress<string>(text => { if (!ct.IsCancellationRequested && Status.StartsWith("Reading object", StringComparison.Ordinal)) Status = text; }), ct);
            ct.ThrowIfCancellationRequested();
            node.Children.Clear();
            var byId = new Dictionary<BacnetObjectId, TreeNode>();
            foreach (var id in objects)
            {
                var child = new TreeNode(NodeKind.Object, ValueText.ObjectName(id), Badge(id.type), 0) { Device = device, ObjectId = id };
                byId[id] = child;
                node.Children.Add(child);
            }
            node.IsExpanded = true;
            var summary = $"Device {device.Instance}: {objects.Count} objects";
            Status = summary;
            var (details, colours, property) = (Settings.AddTreeDetails, Settings.ColouriseStatus, (uint)Settings.DefaultProperty);
            if (!details && !colours) return;

            Status = $"{summary}, reading {(details && colours ? "details and status" : details ? "details" : "status")}...";
            uint[] Wanted(BacnetObjectTypes type) =>
                [.. (details ? [property] : Array.Empty<uint>()).Union(colours ? StatusReader.PropertiesFor(type) : [])];
            // Only the manual operator entry is needed, unless the whole array is being shown.
            var indexes = details && property == StatusReader.PriorityArray ? null
                : new Dictionary<uint, uint> { [StatusReader.PriorityArray] = StatusReader.ManualPriority };
            await session.ReadManyAsync(device, [.. objects.Where(o => Wanted(o.type).Length > 0)], Wanted, (id, values) => post(() =>
            {
                if (!byId.TryGetValue(id, out var child)) return;
                if (details && values.TryGetValue(property, out var detail)) child.SetDetail(ValueText.Format(id.type, property, [.. detail]));
                if (colours) child.Status = StatusReader.Read(values.GetValueOrDefault(StatusReader.Flags), values.GetValueOrDefault(StatusReader.PriorityArray));
            }), ct, indexes);
            if (Status.StartsWith(summary, StringComparison.Ordinal)) Status = summary;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (!ct.IsCancellationRequested) { Status = $"Device {device.Instance}: {e.Message}"; }
        catch (Exception) { /* the session was closed underneath us */ }
    }

    private async Task LoadPropertiesAsync(TreeNode node)
    {
        if (_session is not { } session) return;
        _propertiesCts.Cancel();
        _propertiesCts = new CancellationTokenSource();
        var ct = _propertiesCts.Token;
        var keep = _shown == node ? SelectedRow?.Id : null;
        var (device, id) = (node.Device!, node.ObjectId);

        if (_shown != node) Properties.Clear();
        _shown = node;
        Header = $"Device {device.Instance}  /  {node.Title}";
        Selection = $"[{device.Instance}][{(uint)id.type},{id.instance}]";
        Status = "Reading properties...";
        try
        {
            var rows = await session.ReadPropertiesAsync(device, id, ct);
            ct.ThrowIfCancellationRequested();
            Properties.Clear();
            foreach (var row in rows) Properties.Add(row);
            SelectedRow = rows.FirstOrDefault(r => r.Id == keep);
            if (Settings.ColouriseStatus && node.Kind == NodeKind.Object)
            {
                IList<BacnetValue>? Raw(uint id) => rows.FirstOrDefault(r => r.Id == id && !r.IsError)?.Raw.ToList();
                node.Status = StatusReader.Read(Raw(StatusReader.Flags), Raw(StatusReader.PriorityArray));
            }
            Status = $"{rows.Count} properties read at {DateTime.Now:HH:mm:ss}";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Old values must not be left looking current.
            Properties.Clear();
            Status = e.Message;
        }
        catch (Exception) { /* the session was closed underneath us */ }
    }

    public bool CanRefreshProperties => _shown is not null;

    public Task RefreshPropertiesAsync() => _shown is { } node ? LoadPropertiesAsync(node) : Task.CompletedTask;

    // ---- trend logs, time and export ----

    public static bool IsTrendLog(TreeNode node) => node.Kind == NodeKind.Object
        && node.ObjectId.type is BacnetObjectTypes.OBJECT_TRENDLOG or BacnetObjectTypes.OBJECT_TREND_LOG_MULTIPLE;

    /// <summary>Returns a function that uploads this log, for the trend log window to call.</summary>
    public Func<IProgress<string>, CancellationToken, Task<TrendLogData>>? CreateTrendLogReader(TreeNode node) =>
        _session is { } session ? (progress, ct) => session.ReadTrendLogAsync(node.Device!, node.ObjectId, $"Device {node.Device!.Instance}  /  {node.Title}", progress, ct) : null;

    /// <summary>The device's web page, or null if there is none. The status bar says what happened.</summary>
    public async Task<Uri?> FindWebPageAsync(TreeNode node)
    {
        var instance = node.Device!.Instance;
        if (node.Device.WebAddress is not var (address, isRouter))
        {
            Status = $"Device {instance} is on BACnet/SC, which does not reveal its IP address, so its web page cannot be found";
            return null;
        }
        var whose = isRouter ? $"the router for device {instance}" : $"device {instance}";
        Status = $"Looking for the web page of {whose} at {address}...";
        try
        {
            var page = await WebPage.FindAsync(address, ct: _sessionCts.Token);
            Status = page is null ? $"No web page at {address}: ports 80 and 443 did not answer" : $"Opening {page} for {whose}";
            return page;
        }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary>True for objects such as schedules, whose structure the JSON editor knows.</summary>
    public static bool HasStructure(TreeNode node) => node.Kind == NodeKind.Object && Structures.PropertiesFor(node.ObjectId.type).Length > 0;

    /// <summary>An editor for an object's complex properties.</summary>
    public StructureEditor? CreateStructureEditor(TreeNode node) => _session is { } session
        ? new StructureEditor(session, node.Device!, node.ObjectId, Structures.PropertiesFor(node.ObjectId.type), $"Device {node.Device!.Instance}  /  {node.Title}") : null;

    /// <summary>An editor for one property of the object on screen.</summary>
    public StructureEditor? CreateStructureEditor(PropertyRow row) => _session is { } session && _shown is { } node
        ? new StructureEditor(session, node.Device!, node.ObjectId, [row.Id], $"Device {node.Device!.Instance}  /  {node.Title}  /  {row.Name}") : null;

    /// <summary>True if the property is more than one simple value, so the ordinary Write window does not suit it.</summary>
    public bool IsComplex(PropertyRow row) => _shown is { } node && !row.IsError
        && (Structures.Known(node.ObjectId.type, row.Id) is not null || row.Raw.Count != 1 || !ValueText.WritableTags.Contains(row.Raw[0].Tag));

    public BbmdClient? CreateBbmdClient() => _session?.CreateBbmdClient();

    public async Task SynchroniseTimeAsync(TreeNode node, bool utc)
    {
        if (_session is not { } session) return;
        var ct = _sessionCts.Token;
        var instance = node.Device!.Instance;
        Status = $"Sending the time to device {instance}...";
        try
        {
            var clock = await session.SynchroniseTimeAsync(node.Device, utc, ct);
            Status = clock is null
                ? $"Time sent to device {instance}. Its clock could not be read back"
                : $"Time sent to device {instance}. Its clock now reads {clock}";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Status = $"Device {instance}: {e.Message}"; }
    }

    /// <summary>Devices to export: the given one, or all that have been discovered.</summary>
    public IReadOnlyList<DeviceInfo> DevicesToExport(TreeNode? node) =>
        node?.Device is { } one ? [one] : [.. Networks.SelectMany(n => n.Children).Select(d => d.Device!)];

    public async Task ExportEdeAsync(IReadOnlyList<DeviceInfo> devices, string path)
    {
        if (_session is not { } session) return;
        if (_exporting) { Status = "An export is already running"; return; }
        _exporting = true;
        var ct = _sessionCts.Token;
        var ede = new EdeExport();
        var failed = new List<uint>();
        try
        {
            foreach (var device in devices)
            {
                var done = 0;
                var added = new List<(BacnetObjectId, IReadOnlyDictionary<uint, IList<BacnetValue>>)>();
                Status = $"Exporting device {device.Instance}...";
                try
                {
                    var objects = await session.ReadObjectListAsync(device, null, ct);
                    // The device itself comes first, as in the original's files.
                    objects = [.. objects.OrderBy(o => o.type != BacnetObjectTypes.OBJECT_DEVICE)];
                    await session.ReadManyAsync(device, objects, EdeExport.PropertiesFor, (id, values) =>
                    {
                        added.Add((id, values));
                        if (++done % 10 == 0) post(() => { if (_exporting) Status = $"Exporting device {device.Instance}: {done} of {objects.Count} objects"; });
                    }, ct);
                    foreach (var (id, values) in added) ede.Add(device.Instance, id, values);
                }
                catch (BacnetRequestException) { failed.Add(device.Instance); }
            }
            _exporting = false;
            var problem = failed.Count > 0 ? $". Not exported, no complete reply: device {string.Join(", ", failed)}" : "";
            if (ede.Objects == 0) { Status = "Nothing exported" + problem; return; }
            ede.Save(path, DateTime.Now);
            Status = $"{ede.Objects} objects exported to {Path.GetFileName(path)} and its text files{problem}";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (!ct.IsCancellationRequested) { Status = $"Export failed. {e.Message}"; }
        catch (Exception) { /* the session was closed underneath us */ }
        finally { _exporting = false; }
    }

    // ---- writing ----

    /// <summary>The object whose properties are on screen, captured when the Write window opens.</summary>
    public WriteTarget? CreateWriteTarget(PropertyRow row) =>
        _shown is { } node && _session is { } session ? new WriteTarget(session, node.Device!, node.ObjectId, row, Properties.Any(p => p.Id == 87)) : null;

    private static string Badge(BacnetObjectTypes type)
    {
        if (!Enum.IsDefined(type)) return "?";
        if (type == BacnetObjectTypes.OBJECT_DEVICE) return "DEV";
        var words = ValueText.ObjectTypeName(type).Split(' ');
        return words.Length == 1 ? words[0][..Math.Min(3, words[0].Length)].ToUpperInvariant() : string.Concat(words.Take(3).Select(w => w[0]));
    }

    public void Dispose() => Disconnect();
}

/// <summary>A property about to be written. It stays fixed on its object even if the main window moves on.</summary>
public sealed class WriteTarget(BacnetSession session, DeviceInfo device, BacnetObjectId id, PropertyRow row, bool commandable)
{
    public PropertyRow Row { get; } = row;
    public string Title { get; } = $"[{device.Instance}][{(uint)id.type},{id.instance}]  {ValueText.ObjectName(id)}";

    /// <summary>Priority 8, manual operator, for objects with a priority array. Others ignore priority.</summary>
    public byte? DefaultPriority => commandable && Row.Id == 85 ? (byte)8 : null;

    public BacnetApplicationTags SuggestedTag =>
        Row.Raw.Count > 0 && ValueText.WritableTags.Contains(Row.Raw[0].Tag) ? Row.Raw[0].Tag : BacnetApplicationTags.BACNET_APPLICATION_TAG_REAL;

    public string SuggestedText => Row.Raw.Count == 1 && !Row.IsError ? ValueText.EditText(Row.Raw[0]) : "";

    /// <exception cref="FormatException">The text does not suit the data type.</exception>
    /// <exception cref="BacnetRequestException">The device refused the write or did not answer.</exception>
    public Task WriteAsync(BacnetApplicationTags tag, string text, byte? priority, uint? index) =>
        session.WriteAsync(device, id, Row.Id, ValueText.Parse(tag, text), priority, index);
}
