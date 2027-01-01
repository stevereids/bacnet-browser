using System.Globalization;
using System.IO.BACnet;
using System.Text;

namespace BacnetBrowser.Core;

/// <summary>One line of a trend log. Values holds one entry per logged point.</summary>
public sealed record TrendRecord(int Number, string Timestamp, IReadOnlyList<string> Values, string Status);

public sealed record TrendLogData(string Title, IReadOnlyList<string> Columns, IReadOnlyList<TrendRecord> Records)
{
    public string ToCsv()
    {
        var text = new StringBuilder();
        Csv.AppendRow(text, ["Record", "Timestamp", .. Columns, "Status"]);
        foreach (var r in Records)
            Csv.AppendRow(text, [r.Number.ToString(CultureInfo.InvariantCulture), r.Timestamp, .. r.Values, r.Status]);
        return text.ToString();
    }
}

public static class Csv
{
    public static void AppendRow(StringBuilder text, IEnumerable<string> fields) =>
        text.Append(string.Join(',', fields.Select(Field))).Append("\r\n");

    private static string Field(string value) =>
        value.AsSpan().IndexOfAny(",\"\r\n") < 0 && value.Trim().Length == value.Length ? value : $"\"{value.Replace("\"", "\"\"")}\"";
}

/// <summary>
/// Decodes the log-buffer data of Trend Log and Trend Log Multiple objects. The library has a decoder,
/// but it drops hundredths of a second and cannot read Trend Log Multiple or "any" values.
/// </summary>
internal static class LogBufferDecoder
{
    /// <summary>Splits a ReadRange reply into its records, still encoded.</summary>
    /// <exception cref="FormatException">The data does not follow the standard.</exception>
    public static List<byte[]> Split(byte[] data)
    {
        var records = new List<byte[]>();
        var reader = new TagReader(data);
        while (!reader.AtEnd)
        {
            var start = reader.Position;
            reader.SkipConstructed(0); // timestamp
            reader.SkipConstructed(1); // value
            if (!reader.AtEnd && reader.IsContext(2)) reader.Skip(); // status flags are optional
            records.Add(data[start..reader.Position]);
        }
        return records;
    }

    public static TrendRecord Decode(byte[] record, int number, bool multiple, int columns)
    {
        var reader = new TagReader(record);
        reader.Open(0);
        var date = reader.Take(reader.Header());
        var time = reader.Take(reader.Header());
        reader.Close(0);

        var values = Enumerable.Repeat("", columns).ToArray();
        var notes = new List<string>();
        reader.Open(1);
        if (multiple) DecodeMultiple(reader, values, notes);
        else DecodeSingle(reader, values, notes);
        reader.Close(1);

        if (!reader.AtEnd)
        {
            var bits = Bits(reader.Take(reader.Header()));
            string[] names = ["in alarm", "fault", "overridden", "out of service"];
            notes.AddRange(names.Where((_, i) => i < bits.Length && bits[i] == '1'));
        }
        return new TrendRecord(number, Timestamp(date, time), values, string.Join(", ", notes));
    }

    // log-datum of a Trend Log: status, boolean, real, enumerated, unsigned, signed, bitstring, null, failure, time-change, any
    private static void DecodeSingle(TagReader reader, string[] values, List<string> notes)
    {
        var tag = reader.Peek();
        switch (tag.Number)
        {
            case 0: notes.Add(LogStatus(reader.Take(reader.Header()))); break;
            case 9: notes.Add(ClockChange(reader.Take(reader.Header()))); break;
            default: values[0] = Datum(reader, tag.Number - 1); break;
        }
    }

    // log-data of a Trend Log Multiple: status, a list of values, or time-change
    private static void DecodeMultiple(TagReader reader, string[] values, List<string> notes)
    {
        switch (reader.Peek().Number)
        {
            case 0: notes.Add(LogStatus(reader.Take(reader.Header()))); break;
            case 2: notes.Add(ClockChange(reader.Take(reader.Header()))); break;
            default:
                reader.Open(1);
                for (var i = 0; !reader.IsClosing(1); i++)
                {
                    var text = Datum(reader, reader.Peek().Number);
                    if (i < values.Length) values[i] = text;
                }
                reader.Close(1);
                break;
        }
    }

    /// <summary>boolean 0, real 1, enumerated 2, unsigned 3, signed 4, bitstring 5, null 6, failure 7, any 8.</summary>
    private static string Datum(TagReader reader, int kind)
    {
        var inv = CultureInfo.InvariantCulture;
        if (kind == 7)
        {
            var tag = reader.Peek().Number;
            reader.Open(tag);
            var errorClass = Unsigned(reader.Take(reader.Header()));
            var errorCode = Unsigned(reader.Take(reader.Header()));
            reader.Close(tag);
            return $"<{ValueText.ErrorText((BacnetErrorClasses)errorClass, (BacnetErrorCodes)errorCode)}>";
        }
        if (kind == 8)
        {
            var from = reader.Position;
            reader.Skip();
            return "0x" + Convert.ToHexString(reader.Slice(from));
        }
        var data = reader.Take(reader.Header());
        return kind switch
        {
            0 => data.Length > 0 && data[0] != 0 ? "TRUE" : "FALSE",
            1 when data.Length == 4 => BitConverter.ToSingle([data[3], data[2], data[1], data[0]]).ToString("R", inv),
            2 or 3 => Unsigned(data).ToString(inv),
            4 => Signed(data).ToString(inv),
            5 => Bits(data),
            6 => "",
            _ => throw new FormatException("Unknown log value type"),
        };
    }

    private static string LogStatus(byte[] data)
    {
        var bits = Bits(data);
        string[] names = ["log disabled", "buffer purged", "log interrupted"];
        var set = names.Where((_, i) => i < bits.Length && bits[i] == '1').ToList();
        return set.Count > 0 ? string.Join(", ", set) : "log enabled";
    }

    private static string ClockChange(byte[] data) => data.Length == 4
        ? $"clock changed by {BitConverter.ToSingle([data[3], data[2], data[1], data[0]]).ToString("0.##", CultureInfo.InvariantCulture)} s"
        : "clock changed";

    private static string Timestamp(byte[] date, byte[] time)
    {
        if (date.Length != 4 || time.Length != 4) throw new FormatException("Bad timestamp");
        string Part(byte value, int add = 0, string format = "00") =>
            value == 255 ? new string('*', format.Length) : (value + add).ToString(format, CultureInfo.InvariantCulture);
        return $"{Part(date[0], 1900, "0000")}-{Part(date[1])}-{Part(date[2])} {Part(time[0])}:{Part(time[1])}:{Part(time[2])}.{Part(time[3])}";
    }

    private static ulong Unsigned(byte[] data) => data.Aggregate(0UL, (n, b) => n << 8 | b);

    private static long Signed(byte[] data) => data.Length == 0 ? 0 : data.Skip(1).Aggregate((long)(sbyte)data[0], (n, b) => n << 8 | b);

    private static string Bits(byte[] data) => data.Length < 1 ? "" : string.Concat(
        Enumerable.Range(0, Math.Max(0, (data.Length - 1) * 8 - data[0])).Select(i => (data[1 + i / 8] >> (7 - i % 8) & 1) == 1 ? '1' : '0'));
}
