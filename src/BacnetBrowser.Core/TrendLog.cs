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
        var reader = new Reader(data);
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
        var reader = new Reader(record);
        reader.Open(0);
        var date = reader.Take(reader.Header().Length);
        var time = reader.Take(reader.Header().Length);
        reader.Close(0);

        var values = Enumerable.Repeat("", columns).ToArray();
        var notes = new List<string>();
        reader.Open(1);
        if (multiple) DecodeMultiple(reader, values, notes);
        else DecodeSingle(reader, values, notes);
        reader.Close(1);

        if (!reader.AtEnd)
        {
            var bits = Bits(reader.Take(reader.Header().Length));
            string[] names = ["in alarm", "fault", "overridden", "out of service"];
            notes.AddRange(names.Where((_, i) => i < bits.Length && bits[i] == '1'));
        }
        return new TrendRecord(number, Timestamp(date, time), values, string.Join(", ", notes));
    }

    // log-datum of a Trend Log: status, boolean, real, enumerated, unsigned, signed, bitstring, null, failure, time-change, any
    private static void DecodeSingle(Reader reader, string[] values, List<string> notes)
    {
        var tag = reader.Peek();
        switch (tag.Number)
        {
            case 0: notes.Add(LogStatus(reader.Take(reader.Header().Length))); break;
            case 9: notes.Add(ClockChange(reader.Take(reader.Header().Length))); break;
            default: values[0] = Datum(reader, tag.Number - 1); break;
        }
    }

    // log-data of a Trend Log Multiple: status, a list of values, or time-change
    private static void DecodeMultiple(Reader reader, string[] values, List<string> notes)
    {
        switch (reader.Peek().Number)
        {
            case 0: notes.Add(LogStatus(reader.Take(reader.Header().Length))); break;
            case 2: notes.Add(ClockChange(reader.Take(reader.Header().Length))); break;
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
    private static string Datum(Reader reader, int kind)
    {
        var inv = CultureInfo.InvariantCulture;
        if (kind == 7)
        {
            var tag = reader.Peek().Number;
            reader.Open(tag);
            var errorClass = Unsigned(reader.Take(reader.Header().Length));
            var errorCode = Unsigned(reader.Take(reader.Header().Length));
            reader.Close(tag);
            return $"<{ValueText.ErrorText((BacnetErrorClasses)errorClass, (BacnetErrorCodes)errorCode)}>";
        }
        if (kind == 8)
        {
            var from = reader.Position;
            reader.Skip();
            return "0x" + Convert.ToHexString(reader.Slice(from));
        }
        var data = reader.Take(reader.Header().Length);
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

    private readonly record struct Tag(int Number, bool Context, bool Opening, bool Closing, int Length);

    private sealed class Reader(byte[] data)
    {
        public int Position { get; private set; }
        public bool AtEnd => Position >= data.Length;

        public Tag Peek()
        {
            var at = Position;
            var tag = Header();
            Position = at;
            return tag;
        }

        public Tag Header()
        {
            var first = Next();
            int number = first >> 4, length = first & 7;
            var context = (first & 8) != 0;
            if (number == 15) number = Next();
            if (context && length is 6 or 7 && (first & 8) != 0) return new Tag(number, true, length == 6, length == 7, 0);
            if (length == 5)
            {
                length = Next();
                if (length == 254) length = Next() << 8 | Next();
                else if (length == 255) throw new FormatException("Value too long");
            }
            if (!context && number == 1) length = 0; // an application boolean keeps its value in the tag
            return new Tag(number, context, false, false, length);
        }

        public byte[] Take(int length)
        {
            if (Position + length > data.Length) throw new FormatException("Truncated record");
            Position += length;
            return data[(Position - length)..Position];
        }

        public byte[] Slice(int from) => data[from..Position];
        public bool IsContext(int number) => Peek() is { Context: true, Opening: false, Closing: false } t && t.Number == number;
        public bool IsClosing(int number) => Peek() is { Closing: true } t && t.Number == number;

        public void Open(int number)
        {
            if (Header() is not { Opening: true } t || t.Number != number) throw new FormatException("Unexpected data in log record");
        }

        public void Close(int number)
        {
            if (Header() is not { Closing: true } t || t.Number != number) throw new FormatException("Unexpected data in log record");
        }

        public void SkipConstructed(int number)
        {
            if (Peek() is not { Opening: true } t || t.Number != number) throw new FormatException("Unexpected data in log record");
            Skip();
        }

        /// <summary>Skips one value, including everything nested in it.</summary>
        public void Skip()
        {
            var depth = 0;
            do
            {
                var tag = Header();
                if (tag.Opening) depth++;
                else if (tag.Closing) depth--;
                else Take(tag.Length);
            } while (depth > 0);
        }

        private byte Next() => Position < data.Length ? data[Position++] : throw new FormatException("Truncated record");
    }
}
