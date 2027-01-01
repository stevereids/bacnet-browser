using System.Buffers.Binary;
using System.Globalization;
using System.IO.BACnet;
using System.Text;

namespace BacnetBrowser.Core;

/// <summary>One BACnet tag. <paramref name="Length"/> is the size of the data after it, or a boolean's own value.</summary>
internal readonly record struct Tag(int Number, bool Context, bool Opening, bool Closing, int Length);

/// <summary>Walks through BACnet-encoded data (ASHRAE 135 clause 20.2).</summary>
internal sealed class TagReader(byte[] data)
{
    public int Position { get; private set; }
    public bool AtEnd => Position >= data.Length;

    /// <summary>Character set of the last text read. Written back the same way.</summary>
    public byte CharacterSet { get; set; }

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
        if (context && length is 6 or 7) return new Tag(number, true, length == 6, length == 7, 0);
        if (length == 5)
        {
            length = Next();
            if (length == 254) length = Next() << 8 | Next();
            else if (length == 255) length = checked(Next() << 24 | Next() << 16 | Next() << 8 | Next());
            if (length < 0) throw Bad();
        }
        return new Tag(number, context, false, false, length);
    }

    /// <summary>The data belonging to a tag just read. An application boolean has none.</summary>
    public byte[] Take(Tag tag) => tag is { Context: false, Number: 1 } ? [(byte)tag.Length] : Take(tag.Length);

    private byte[] Take(int length)
    {
        if (length > data.Length - Position) throw Bad();
        Position += length;
        return data[(Position - length)..Position];
    }

    public byte[] Slice(int from) => data[from..Position];
    public bool IsContext(int number) => !AtEnd && Peek() is { Context: true, Opening: false, Closing: false } t && t.Number == number;
    public bool IsOpening(int number) => !AtEnd && Peek() is { Opening: true } t && t.Number == number;
    public bool IsClosing(int number) => !AtEnd && Peek() is { Closing: true } t && t.Number == number;
    public bool AtClosing => !AtEnd && Peek().Closing;

    public void Open(int number)
    {
        if (Header() is not { Opening: true } t || t.Number != number) throw Bad();
    }

    public void Close(int number)
    {
        if (Header() is not { Closing: true } t || t.Number != number) throw Bad();
    }

    public void SkipConstructed(int number)
    {
        if (!IsOpening(number)) throw Bad();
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
            else Take(tag);
        } while (depth > 0);
        if (depth < 0) throw Bad();
    }

    private byte Next() => Position < data.Length ? data[Position++] : throw Bad();

    public static FormatException Bad() => new("The data does not have the expected structure.");
}

internal sealed class TagWriter
{
    private readonly MemoryStream _out = new();

    public byte CharacterSet { get; init; }
    public byte[] ToArray() => _out.ToArray();

    public void Open(int number) => Start(number, 0x08 | 6);
    public void Close(int number) => Start(number, 0x08 | 7);

    private void Start(int number, int low)
    {
        if (number < 15) _out.WriteByte((byte)(number << 4 | low));
        else { _out.WriteByte((byte)(0xF0 | low)); _out.WriteByte((byte)number); }
    }

    /// <summary>Writes a value as an application type, or with a context tag if one is given.</summary>
    public void Primitive(int applicationType, int? context, byte[] data)
    {
        if (context is null && applicationType == 1) { Start(1, data[0]); return; }
        var cls = context is null ? 0 : 0x08;
        var number = context ?? applicationType;
        Start(number, cls | Math.Min(data.Length, 5));
        if (data.Length >= 5)
        {
            if (data.Length <= 253) _out.WriteByte((byte)data.Length);
            else if (data.Length <= 65535) _out.Write([254, (byte)(data.Length >> 8), (byte)data.Length]);
            else _out.Write([255, (byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        }
        _out.Write(data);
    }
}

/// <summary>Conversions between the data of BACnet's basic types and text or numbers.</summary>
internal static class Basic
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] Days = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    public static ulong Unsigned(byte[] d) => d.Length is > 0 and <= 8 ? d.Aggregate(0UL, (n, b) => n << 8 | b) : throw TagReader.Bad();
    public static long Signed(byte[] d) => d.Length is > 0 and <= 8 ? d.Skip(1).Aggregate((long)(sbyte)d[0], (n, b) => n << 8 | b) : throw TagReader.Bad();
    public static float Real(byte[] d) => d.Length == 4 ? BinaryPrimitives.ReadSingleBigEndian(d) : throw TagReader.Bad();
    public static double Double(byte[] d) => d.Length == 8 ? BinaryPrimitives.ReadDoubleBigEndian(d) : throw TagReader.Bad();

    public static byte[] Unsigned(ulong n)
    {
        var bytes = new List<byte>();
        do { bytes.Insert(0, (byte)n); n >>= 8; } while (n > 0);
        return [.. bytes];
    }

    public static byte[] Signed(long n)
    {
        var bytes = new List<byte>();
        do { bytes.Insert(0, (byte)n); n >>= 8; } while (n is not (0 or -1) || (sbyte)bytes[0] < 0 != n < 0);
        return [.. bytes];
    }

    public static byte[] Real(float f) { var d = new byte[4]; BinaryPrimitives.WriteSingleBigEndian(d, f); return d; }
    public static byte[] Double(double f) { var d = new byte[8]; BinaryPrimitives.WriteDoubleBigEndian(d, f); return d; }

    // ---- text ----

    // The character sets devices really use: 0 is UTF-8, 4 is two-byte Unicode and 5 is Western European.
    private static Encoding? Charset(byte set) => set switch
    {
        0 => new UTF8Encoding(false, true),
        4 => new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true),
        5 => Encoding.GetEncoding("iso-8859-1", new EncoderExceptionFallback(), new DecoderExceptionFallback()),
        _ => null,
    };

    public static string Text(byte[] d)
    {
        if (d.Length == 0) throw TagReader.Bad();
        try { return (Charset(d[0]) ?? throw TagReader.Bad()).GetString(d, 1, d.Length - 1); }
        catch (DecoderFallbackException) { throw TagReader.Bad(); }
    }

    public static byte[] Text(string text, byte set)
    {
        try { return [set, .. Charset(set)!.GetBytes(text)]; }
        catch (EncoderFallbackException) { throw new FormatException("contains a character this device's character set does not have"); }
    }

    // ---- bits ----

    public static string Bits(byte[] d)
    {
        if (d.Length == 0 || d[0] > 7 || (d.Length == 1 && d[0] != 0)) throw TagReader.Bad();
        return string.Concat(Enumerable.Range(0, (d.Length - 1) * 8 - d[0]).Select(i => (d[1 + i / 8] >> (7 - i % 8) & 1) == 1 ? '1' : '0'));
    }

    public static byte[] Bits(string bits)
    {
        if (!bits.All(c => c is '0' or '1')) throw new FormatException("must be made of 0s and 1s");
        var d = new byte[1 + (bits.Length + 7) / 8];
        d[0] = (byte)((8 - bits.Length % 8) % 8);
        for (var i = 0; i < bits.Length; i++)
            if (bits[i] == '1') d[1 + i / 8] |= (byte)(0x80 >> i % 8);
        return d;
    }

    // ---- dates: "2026-12-25", "*-12-25", "*-*-last", "*-*-* mon" ----

    public static string Date(byte[] d)
    {
        if (d.Length != 4 || d[1] is 0 or (> 14 and < 255) || d[2] is 0 or (> 34 and < 255) || d[3] is 0 or (> 7 and < 255)) throw TagReader.Bad();
        var year = d[0] == 255 ? "*" : (1900 + d[0]).ToString(Inv);
        var month = d[1] switch { 255 => "*", 13 => "odd", 14 => "even", var m => m.ToString("00", Inv) };
        var day = d[2] switch { 255 => "*", 32 => "last", 33 => "odd", 34 => "even", var n => n.ToString("00", Inv) };
        // The weekday is only worth showing when it says something the date does not.
        var expected = Weekday(d[0], d[1], d[2]);
        var weekday = d[3] == expected ? "" : d[3] == 255 ? " any" : " " + Days[d[3] - 1];
        return $"{year}-{month}-{day}{weekday}";
    }

    public static byte[] Date(string text)
    {
        var halves = text.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var p = halves.Length is 1 or 2 ? halves[0].Split('-') : [];
        if (p.Length != 3) throw Wrong();
        var year = p[0] == "*" ? 255 : Number(p[0], 1900, 2154) - 1900;
        var month = p[1] switch { "*" => 255, "odd" => 13, "even" => 14, _ => Number(p[1], 1, 12) };
        var day = p[2] switch { "*" => 255, "last" => 32, "odd" => 33, "even" => 34, _ => Number(p[2], 1, 31) };
        if (day <= 31 && month <= 12 && day > DateTime.DaysInMonth(year == 255 ? 2000 : 1900 + year, month))
            throw new FormatException($"is not a real date: month {month} has no day {day}");
        var weekday = Weekday(year, month, day);
        if (halves.Length == 2)
        {
            var named = halves[1] == "any" ? 255 : Array.IndexOf(Days, halves[1]) + 1;
            if (named == 0) throw new FormatException("must end in mon, tue, wed, thu, fri, sat, sun or any, if a weekday is given");
            if (weekday != 255 && named != 255 && named != weekday) throw new FormatException($"falls on a {Days[weekday - 1]}, not a {halves[1]}");
            weekday = named;
        }
        return [(byte)year, (byte)month, (byte)day, (byte)weekday];

        static FormatException Wrong() => new("must be a date such as 2026-12-25, with * for any year, month or day");
        static int Number(string s, int low, int high) =>
            int.TryParse(s, NumberStyles.None, Inv, out var n) && n >= low && n <= high ? n : throw Wrong();
    }

    private static int Weekday(int year, int month, int day) =>
        year < 255 && month <= 12 && day <= 31 && day <= DateTime.DaysInMonth(1900 + year, month)
            ? ((int)new DateTime(1900 + year, month, day).DayOfWeek + 6) % 7 + 1 : 255;

    // ---- times: "08:00:00", "08:00:00.50", "*:*:*.*" ----

    public static string Time(byte[] d)
    {
        if (d.Length != 4 || d[0] is > 23 and < 255 || d[1] is > 59 and < 255 || d[2] is > 59 and < 255 || d[3] is > 99 and < 255) throw TagReader.Bad();
        string P(byte b) => b == 255 ? "*" : b.ToString("00", Inv);
        return $"{P(d[0])}:{P(d[1])}:{P(d[2])}" + (d[3] == 0 ? "" : "." + P(d[3]));
    }

    public static byte[] Time(string text)
    {
        var halves = text.Trim().Split('.');
        var p = halves[0].Split(':');
        if (halves.Length > 2 || p.Length is not (2 or 3)) throw Wrong();
        return [Part(p[0], 23), Part(p[1], 59), p.Length == 3 ? Part(p[2], 59) : (byte)0, halves.Length == 2 ? Part(halves[1], 99) : (byte)0];

        static FormatException Wrong() => new("must be a time from 00:00:00 to 23:59:59, such as 08:30:00");
        static byte Part(string s, int high) => s == "*" ? (byte)255
            : s.Length is 1 or 2 && int.TryParse(s, NumberStyles.None, Inv, out var n) && n <= high ? (byte)n : throw Wrong();
    }

    // ---- object identifiers: "analog-input:1" ----

    public static string TypeName(uint type) => Enum.IsDefined((BacnetObjectTypes)type)
        ? ValueText.ObjectTypeName((BacnetObjectTypes)type).ToLowerInvariant().Replace(' ', '-') : type.ToString(Inv);

    public static string ObjectId(byte[] d)
    {
        if (d.Length != 4) throw TagReader.Bad();
        var n = BinaryPrimitives.ReadUInt32BigEndian(d);
        return $"{TypeName(n >> 22)}:{n & 0x3FFFFF}";
    }

    private static readonly Lazy<Dictionary<string, uint>> TypeNumbers = new(() =>
        Enum.GetValues<BacnetObjectTypes>().Select(t => (uint)t).Where(t => t <= 1023).Distinct().ToDictionary(TypeName, t => t));

    public static byte[] ObjectId(string text)
    {
        var p = text.Trim().ToLowerInvariant().Split(':');
        if (p.Length != 2 || !uint.TryParse(p[1], NumberStyles.None, Inv, out var instance) || instance > 4194303)
            throw new FormatException("must be an object such as analog-input:1");
        if (!TypeNumbers.Value.TryGetValue(p[0], out var type) && !(uint.TryParse(p[0], NumberStyles.None, Inv, out type) && type <= 1023))
            throw new FormatException($"has an unknown object type, \"{p[0]}\"");
        var d = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(d, type << 22 | instance);
        return d;
    }
}
