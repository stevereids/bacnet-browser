using System.Globalization;
using System.IO.BACnet;

namespace BacnetBrowser.Core;

/// <summary>
/// Property descriptions from a text file that anyone can extend, on top of the standard names.
/// Different manufacturers use the same proprietary numbers for different things, so entries can be
/// limited to one vendor, one object type, or both. Anything the file leaves out falls back to the
/// vendor names built into the program.
/// </summary>
public sealed class PropertyNames
{
    private readonly Dictionary<(uint Vendor, uint ObjectType, uint Property), string> _names = [];
    private readonly List<string> _problems = [];
    private const uint Any = uint.MaxValue;
    private static readonly Lazy<PropertyNames> BuiltIn = new(LoadBuiltIn);

    public int Count => _names.Count;

    /// <summary>Lines that could not be used. The rest of the file still applies.</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>One line for the status bar, or empty when there is nothing to say.</summary>
    public string Summary => _problems.Count > 0
        ? $"Property names: {_problems[0]}" + (_problems.Count > 1 ? $" (and {_problems.Count - 1} more)" : "")
        : _names.Count > 0 ? $"{_names.Count} property name{(_names.Count == 1 ? "" : "s")} loaded" : "";

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(BrowserSettings.DefaultPath)!, "property-names.txt");

    /// <summary>The most specific description that applies, or the standard name.</summary>
    public string Describe(uint vendor, BacnetObjectTypes objectType, uint property) =>
        Find(vendor, objectType, property)
        ?? BuiltIn.Value.Find(vendor, objectType, property)
        ?? ValueText.PropertyName(property);

    private string? Find(uint vendor, BacnetObjectTypes objectType, uint property)
    {
        var type = (uint)objectType;
        return _names.GetValueOrDefault((vendor, type, property))
            ?? _names.GetValueOrDefault((vendor, Any, property))
            ?? _names.GetValueOrDefault((Any, type, property))
            ?? _names.GetValueOrDefault((Any, Any, property));
    }

    /// <summary>
    /// Property numbers the user's own file names for this vendor and object type. The built-in names are
    /// left out: there are over a thousand, far too many to try one by one on a slow device.
    /// </summary>
    public IEnumerable<uint> KnownFor(uint vendor, BacnetObjectTypes objectType) => _names.Keys
        .Where(k => (k.Vendor == vendor || k.Vendor == Any) && (k.ObjectType == (uint)objectType || k.ObjectType == Any))
        .Select(k => k.Property).Distinct().Order();

    /// <summary>Loads the user's own file, creating a commented starter file the first time.</summary>
    public static PropertyNames LoadDefault()
    {
        try
        {
            if (!File.Exists(DefaultPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DefaultPath)!);
                File.WriteAllText(DefaultPath, Starter);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
        return Load(DefaultPath);
    }

    private static PropertyNames LoadBuiltIn()
    {
        using var stream = typeof(PropertyNames).Assembly.GetManifestResourceStream("VendorPropertyNames.txt")!;
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n'));
    }

    public static PropertyNames Load(string path)
    {
        try { return Parse(File.ReadAllLines(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            var names = new PropertyNames();
            names._problems.Add($"could not read {path}");
            return names;
        }
    }

    public static PropertyNames Parse(IEnumerable<string> lines)
    {
        var names = new PropertyNames();
        (uint Vendor, uint ObjectType)? section = (Any, Any);
        var number = 0;
        foreach (var raw in lines)
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[')
            {
                section = ParseSection(line);
                if (section is null) names._problems.Add($"line {number}: section {line} not understood, so its entries are ignored");
                continue;
            }
            var equals = line.IndexOf('=');
            var text = equals < 0 ? "" : line[(equals + 1)..].Trim();
            if (text.Length == 0 || !uint.TryParse(line[..Math.Max(equals, 0)].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id > 4194303)
                names._problems.Add($"line {number}: expected \"number = description\"");
            else if (section is { } s)
                names._names[(s.Vendor, s.ObjectType, id)] = text;
        }
        return names;
    }

    // [All]   [Vendor 7]   [Object 0]   [Vendor 7, Object Analog Input]
    private static (uint, uint)? ParseSection(string line)
    {
        if (!line.EndsWith(']')) return null;
        uint vendor = Any, type = Any;
        foreach (var part in line[1..^1].Split(',', StringSplitOptions.TrimEntries))
        {
            if (part.Equals("All", StringComparison.OrdinalIgnoreCase)) continue;
            var words = part.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (words.Length != 2) return null;
            var isNumber = uint.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n);
            if (words[0].Equals("Vendor", StringComparison.OrdinalIgnoreCase) && isNumber && n <= 65535) vendor = n;
            else if (words[0].Equals("Object", StringComparison.OrdinalIgnoreCase) && (isNumber ? n <= 1023 : TypeByName(words[1], out n))) type = n;
            else return null;
        }
        return (vendor, type);
    }

    private static bool TypeByName(string name, out uint number)
    {
        foreach (var t in Enum.GetValues<BacnetObjectTypes>())
        {
            if (!ValueText.ObjectTypeName(t).Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            number = (uint)t;
            return true;
        }
        number = 0;
        return false;
    }

    private const string Starter = """
        # BACnet Browser property names
        #
        # Add a line for each property:   number = description
        # The file is read when BACnet Browser starts.
        #
        # A heading limits the lines below it. The most specific match is used:
        #   [All]                              every device
        #   [Object Analog Input]              one object type, by name or number
        #   [Vendor 999]                       one manufacturer, by BACnet vendor ID
        #   [Vendor 999, Object 130]           one object type from one manufacturer
        #
        # Lines starting with # are ignored. To use this example, remove the # signs
        # and put in your own numbers:
        #
        # [Vendor 999]
        # 5001 = Commissioning status
        # 5002 = Last service date

        """;
}
