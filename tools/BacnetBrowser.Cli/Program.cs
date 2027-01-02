// The BACnet engine without the user interface, for quick checks and scripting.
using System.IO.BACnet;
using BacnetBrowser.Core;

const string usage = """
    bacnet-cli [options] devices                          list networks and devices
    bacnet-cli [options] objects <device>                 list a device's objects
    bacnet-cli [options] props   <device> <type:inst>     list an object's properties
    bacnet-cli [options] write   <device> <type:inst> <property> <data type> <value> [priority]

    bacnet-cli [options] trend   <device> <type:inst>     upload a trend log as CSV
    bacnet-cli [options] ede     <device> <file.csv>      export a device as EDE
    bacnet-cli [options] time    <device> [utc]           send this computer's time

    bacnet-cli [options] save                             keep these options as the program's settings

    Options: --interface <ip>  --bbmd <ip[:port]>  --port <port>  --timeout <ms>  --wait <ms>  --properties <file>
    BACnet/SC: --sc-hub <wss://host:port>  --sc-failover <wss://host:port>  --sc-cert <file>  --sc-key <file>
               --sc-pass <password>  --sc-ca <file>
    Without options, the settings saved by BACnet Browser are used.
    --interface selects port 47808 and --bbmd selects port 0, unless --port comes after them.
    Example: bacnet-cli write 1010 1:1 85 real 7.04 8
    """;

var settings = BrowserSettings.Load();
PropertyNames? names = null;
var wait = 3000;
var words = new List<string>();
try
{
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--interface": settings.Interface = args[++i]; settings.SecureConnect = false; settings.ForeignDevice = ""; settings.Port = BrowserSettings.StandardPort; break;
            case "--properties": names = PropertyNames.Load(args[++i]); break;
            case "--port": settings.Port = int.Parse(args[++i]); break;
            case "--timeout": settings.ApduTimeout = int.Parse(args[++i]); break;
            case "--wait": wait = int.Parse(args[++i]); break;
            case "--bbmd":
                var parts = args[++i].Split(':');
                settings.SecureConnect = false;
                settings.ForeignDevice = parts[0];
                settings.Port = 0;
                if (parts.Length > 1) settings.BbmdPort = int.Parse(parts[1]);
                break;
            case "--sc-hub": settings.ScHub = args[++i]; settings.SecureConnect = true; break;
            case "--sc-failover": settings.ScFailoverHub = args[++i]; break;
            case "--sc-cert": settings.ScCertificate = Path.GetFullPath(args[++i]); break;
            case "--sc-key": settings.ScPrivateKey = Path.GetFullPath(args[++i]); break;
            case "--sc-pass": settings.ScPassword = args[++i]; break;
            case "--sc-ca": settings.ScAuthority = Path.GetFullPath(args[++i]); break;
            default: words.Add(args[i]); break;
        }
    }
    if (words.Count == 0) { Console.WriteLine(usage); return 1; }

    if (words[0] == "save")
    {
        if ((settings.Validate() ?? settings.CheckCertificates()) is { } wrong) throw new InvalidOperationException(wrong);
        settings.Save();
        Console.WriteLine($"Saved to {BrowserSettings.DefaultPath}");
        return 0;
    }

    names ??= File.Exists(PropertyNames.DefaultPath) ? PropertyNames.Load(PropertyNames.DefaultPath) : new PropertyNames();
    foreach (var problem in names.Problems) Console.Error.WriteLine($"Property names: {problem}");
    using var session = new BacnetSession(settings, names);
    var devices = new Dictionary<uint, DeviceInfo>();
    var networks = new SortedSet<ushort>();
    session.DeviceFound += d => { lock (devices) devices[d.Instance] = d; };
    session.NetworkFound += n => { lock (devices) networks.Add(n); };
    session.Start();
    await session.ReadyAsync();
    Console.Error.WriteLine(session.Description);
    if (settings.UseForeignDevice) await Task.Delay(300); // let the BBMD accept the registration first

    if (words[0] == "devices")
    {
        session.Discover();
        await Task.Delay(wait);
        lock (devices)
        {
            networks.UnionWith(devices.Values.Select(d => d.Network));
            foreach (var n in networks)
            {
                Console.WriteLine(n == 0 ? "Local Network" : $"Network {n}");
                foreach (var d in devices.Values.Where(d => d.Network == n).OrderBy(d => d.Instance))
                    Console.WriteLine($"  Device {d.Instance}  {d.AddressText}  vendor {d.VendorId}");
            }
        }
        return 0;
    }

    var instance = uint.Parse(words[1]);
    session.Discover(instance, instance);
    DeviceInfo? device = null;
    for (var t = 0; t < wait && device is null; t += 50)
    {
        await Task.Delay(50);
        lock (devices) devices.TryGetValue(instance, out device);
    }
    if (device is null) { Console.Error.WriteLine($"Device {instance} did not answer."); return 2; }

    switch (words[0])
    {
        case "objects":
            var objects = await session.ReadObjectListAsync(device);
            var details = new Dictionary<BacnetObjectId, string>();
            await session.ReadDetailsAsync(device, objects, (id, text) => details[id] = text);
            foreach (var o in objects) Console.WriteLine($"{ValueText.ObjectName(o)}  {details.GetValueOrDefault(o)}");
            break;
        case "props":
            await ShowAsync(ObjectId(words[2]));
            break;
        case "write":
            var target = ObjectId(words[2]);
            var tag = ValueText.WritableTags.First(t => ValueText.TagName(t).Replace(" ", "").StartsWith(words[4], StringComparison.OrdinalIgnoreCase));
            await session.WriteAsync(device, target, uint.Parse(words[3]), ValueText.Parse(tag, words[5]),
                words.Count > 6 ? byte.Parse(words[6]) : null, null);
            await ShowAsync(target);
            break;
        case "trend":
            var log = await session.ReadTrendLogAsync(device, ObjectId(words[2]), words[2], new Progress<string>(Console.Error.WriteLine));
            Console.Write(log.ToCsv());
            break;
        case "ede":
            var ede = new EdeExport();
            await session.ReadManyAsync(device, await session.ReadObjectListAsync(device), EdeExport.PropertiesFor, (id, values) => ede.Add(device.Instance, id, values));
            foreach (var name in ede.Save(Path.GetFullPath(words[2]), DateTime.Now)) Console.WriteLine(name);
            break;
        case "time":
            Console.WriteLine($"Device clock: {await session.SynchroniseTimeAsync(device, words.Count > 2 && words[2] == "utc") ?? "could not be read"}");
            break;
        default:
            Console.WriteLine(usage);
            return 1;
    }
    return 0;

    async Task ShowAsync(BacnetObjectId id)
    {
        foreach (var row in await session.ReadPropertiesAsync(device, id))
            Console.WriteLine($"{row.Id,6}  {row.Name,-32}  {row.Value}");
    }
}
catch (ArgumentOutOfRangeException) { Console.WriteLine(usage); return 1; }
catch (Exception e) { Console.Error.WriteLine(e.Message); return 3; }

static BacnetObjectId ObjectId(string text) =>
    (BacnetObjectId)ValueText.Parse(BacnetApplicationTags.BACNET_APPLICATION_TAG_OBJECT_ID, text).Value;
