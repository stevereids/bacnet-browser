using System.Globalization;
using System.IO.BACnet;
using System.Text;

namespace BacnetBrowser.Core;

/// <summary>
/// Builds an Engineering Data Exchange (EDE) export in the layout of the original BACnet Browser: a main
/// file of objects plus separate state-text and unit-text files.
/// </summary>
public sealed class EdeExport
{
    // Values the main file has columns for. Texts of binary and multi-state objects go in the state-text file.
    private const uint Name = 77, Description = 28, Units = 117, MinPresent = 69, MaxPresent = 65, HighLimit = 45, LowLimit = 59,
        InactiveText = 46, ActiveText = 4, StateText = 110;

    private readonly StringBuilder _rows = new();
    private readonly List<string[]> _stateTexts = [];
    private readonly Dictionary<string, int> _stateReferences = [];

    public int Objects { get; private set; }

    /// <summary>The properties to read from each type of object.</summary>
    public static uint[] PropertiesFor(BacnetObjectTypes type) => type switch
    {
        BacnetObjectTypes.OBJECT_ANALOG_INPUT or BacnetObjectTypes.OBJECT_ANALOG_OUTPUT or BacnetObjectTypes.OBJECT_ANALOG_VALUE
            or BacnetObjectTypes.OBJECT_INTEGER_VALUE or BacnetObjectTypes.OBJECT_POSITIVE_INTEGER_VALUE or BacnetObjectTypes.OBJECT_LARGE_ANALOG_VALUE
            => [Name, Description, Units, MinPresent, MaxPresent, HighLimit, LowLimit],
        BacnetObjectTypes.OBJECT_ACCUMULATOR => [Name, Description, Units],
        BacnetObjectTypes.OBJECT_BINARY_INPUT or BacnetObjectTypes.OBJECT_BINARY_OUTPUT or BacnetObjectTypes.OBJECT_BINARY_VALUE
            => [Name, Description, InactiveText, ActiveText],
        BacnetObjectTypes.OBJECT_MULTI_STATE_INPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_OUTPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_VALUE
            => [Name, Description, StateText],
        _ => [Name, Description],
    };

    public void Add(uint device, BacnetObjectId id, IReadOnlyDictionary<uint, IList<BacnetValue>> properties)
    {
        var type = (uint)id.type;
        Csv.AppendRow(_rows,
        [
            $"Dev{device}Obj{type}Ins{id.instance}", $"{device}", Text(Name), $"{type}", $"{id.instance}", Text(Description),
            "", Number(MinPresent), Number(MaxPresent), "", "", Number(HighLimit), Number(LowLimit), StateReference(), Number(Units), "",
        ]);
        Objects++;

        // One row per object: line breaks inside a name or description would split it.
        string Text(uint p) => properties.TryGetValue(p, out var v) && v.Count > 0 ? OneLine(v[0].Value as string ?? "") : "";

        string Number(uint p) => !properties.TryGetValue(p, out var v) || v.Count != 1 ? "" : v[0].Value switch
        {
            // Devices report "no limit" as infinity or the largest number there is.
            float f => float.IsFinite(f) && Math.Abs(f) < 3.4e38f ? f.ToString("0.######", CultureInfo.InvariantCulture) : "",
            double d => double.IsFinite(d) && Math.Abs(d) < 1.7e308 ? d.ToString("0.######", CultureInfo.InvariantCulture) : "",
            uint or int or ulong or long => Convert.ToString(v[0].Value, CultureInfo.InvariantCulture)!,
            _ => "",
        };

        string StateReference()
        {
            string[] texts = properties.TryGetValue(StateText, out var states)
                ? [.. states.Select(s => OneLine(s.Value as string ?? ""))]
                : [Text(InactiveText), Text(ActiveText)];
            if (texts.All(t => t.Length == 0)) return "";
            var key = string.Join('\0', texts);
            if (!_stateReferences.TryGetValue(key, out var reference))
            {
                _stateReferences[key] = reference = 100 + _stateTexts.Count;
                _stateTexts.Add([$"{reference}", .. texts]);
            }
            return $"{reference}";
        }
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    /// <summary>Writes the three files. Returns their names.</summary>
    /// <param name="path">The main file. The others take its name with StateTexts and UnitTexts added.</param>
    public IReadOnlyList<string> Save(string path, DateTime now)
    {
        var stem = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path));
        var extension = Path.GetExtension(path);
        string states = $"{stem}StateTexts{extension}", units = $"{stem}UnitTexts{extension}";

        var main = new StringBuilder();
        void Header(params string[] fields) => Csv.AppendRow(main, fields.Concat(Enumerable.Repeat("", 16)).Take(16));
        Header("# Proposal_Engineering-Data-Exchange - B.I.G.-EU");
        Header("# PROJECT_NAME", Path.GetFileNameWithoutExtension(path));
        Header("# VERSION_OF_REFERENCEFILE", "1");
        Header("# TIMESTAMP_OF_LAST_CHANGE", now.ToString("dd. MM yyyy", CultureInfo.InvariantCulture));
        Header("# AUTHOR_OF_LAST_CHANGE");
        Header("# VERSION_OF_LAYOUT", "2.1");
        Header(["# mandatory", .. Enumerable.Repeat("mandatory", 4), .. Enumerable.Repeat("optional", 11)]);
        Header("# keyname", "device obj.-instance", "object-name", "object-type", "object-instance", "description", "present-value-default",
            "min-present-value", "max-present-value", "settable", "supports COV", "hi-limit", "low-limit", "state-text-reference", "unit-code", "vendor-specific-address");
        Write(path, main.Append(_rows).ToString());

        var stateFile = new StringBuilder("#State Text Reference\r\n#Reference Number,Text 1 or Inactive-Text,Text 2 or Active-Text,Text 3,...,Text n\r\n");
        foreach (var row in _stateTexts) Csv.AppendRow(stateFile, row);
        Write(states, stateFile.ToString());

        // The original wrote this file, with its degree signs, in the Windows Western character set.
        File.WriteAllText(units, "#Encoding of BACnet Engineering Units\r\n#Code,Unit Text\r\n" + UnitTexts(), Encoding.Latin1);
        return [path, states, units];
    }

    // Plain text for tools that expect it, and marked as UTF-8 only when accented characters need it.
    private static void Write(string path, string text) =>
        File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: !text.All(char.IsAscii)));

    private static string UnitTexts()
    {
        using var stream = typeof(EdeExport).Assembly.GetManifestResourceStream("EdeUnitTexts.csv")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\r\n");
    }
}
