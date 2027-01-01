using System.IO.BACnet;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BacnetBrowser.Core;

/// <summary>A mistake in edited JSON, with the place it was found.</summary>
public sealed class StructureException(string path, string problem) : Exception(path.Length == 0 ? problem : $"{path}: {problem}");

/// <summary>
/// The structure of a BACnet data type, able to turn its encoding into JSON and back. Composed in
/// <see cref="Structures"/> from the productions in ASHRAE 135 clause 21.
/// </summary>
internal abstract class Shape
{
    /// <summary>For a BACnet array, what each element is, so that elements can be handled one by one.</summary>
    public virtual Shape? Element => null;

    public abstract JsonNode? Read(TagReader r, int? tag = null);
    public abstract void Write(JsonElement json, TagWriter w, string path, int? tag = null);

    protected static T Wrapped<T>(TagReader r, int? tag, Func<T> read)
    {
        if (tag is not { } n) return read();
        r.Open(n);
        var result = read();
        r.Close(n);
        return result;
    }

    protected static void Wrapped(TagWriter w, int? tag, Action write)
    {
        if (tag is { } n) w.Open(n);
        write();
        if (tag is { } m) w.Close(m);
    }

    protected static string Join(string path, string part) => path.Length == 0 ? part : $"{path} > {part}";

    protected static IEnumerable<JsonElement> Items(JsonElement json, string path) =>
        json.ValueKind == JsonValueKind.Array ? json.EnumerateArray() : throw new StructureException(path, "must be a list in [ ] brackets");

    protected static void Expect(JsonElement json, string path, IReadOnlyCollection<string> names, IReadOnlyCollection<string> required)
    {
        if (json.ValueKind != JsonValueKind.Object) throw new StructureException(path, $"must be an object in {{ }} brackets with {string.Join(", ", names)}");
        foreach (var p in json.EnumerateObject())
            if (!names.Contains(p.Name)) throw new StructureException(path, $"\"{p.Name}\" is not expected here. Use {string.Join(", ", names)}");
        foreach (var n in required)
            if (!json.TryGetProperty(n, out _)) throw new StructureException(path, $"\"{n}\" is missing");
    }
}

/// <summary>One of BACnet's basic types, by application tag number.</summary>
internal class Primitive(int type) : Shape
{
    public static readonly string[] Names = ["null", "boolean", "unsigned", "signed", "real", "double", "octet-string", "character-string", "bit-string", "enumerated", "date", "time", "object-identifier"];

    public int Type { get; } = type;

    public override JsonNode? Read(TagReader r, int? tag = null)
    {
        var t = r.Header();
        if (t.Opening || t.Closing || t.Context != tag.HasValue || t.Number != (tag ?? Type)) throw TagReader.Bad();
        var data = r.Take(t);
        if (Type == 7 && data.Length > 0) r.CharacterSet = data[0];
        return FromData(data);
    }

    public override void Write(JsonElement json, TagWriter w, string path, int? tag = null)
    {
        try { w.Primitive(Type, tag, ToData(json, w.CharacterSet)); }
        catch (FormatException e) { throw new StructureException(path, e.Message); }
    }

    protected virtual JsonNode? FromData(byte[] d)
    {
        switch (Type)
        {
            case 0: return d.Length == 0 ? null : throw TagReader.Bad();
            case 1: return d is [0 or 1] ? d[0] == 1 : throw TagReader.Bad();
            case 2 or 9: return Basic.Unsigned(d);
            case 3: return Basic.Signed(d);
            case 4: var f = Basic.Real(d); return float.IsFinite(f) ? f : Special(f);
            case 5: var g = Basic.Double(d); return double.IsFinite(g) ? g : Special(g);
            case 6: return Convert.ToHexString(d);
            case 7: return Basic.Text(d);
            case 8: return Basic.Bits(d);
            case 10: return Basic.Date(d);
            case 11: return Basic.Time(d);
            case 12: return Basic.ObjectId(d);
            default: throw TagReader.Bad();
        }
        static string Special(double v) => double.IsNaN(v) ? "NaN" : v > 0 ? "Infinity" : "-Infinity";
    }

    protected virtual byte[] ToData(JsonElement json, byte characterSet)
    {
        switch (Type)
        {
            case 0: return json.ValueKind == JsonValueKind.Null ? [] : throw new FormatException("must be null");
            case 1:
                return json.ValueKind switch { JsonValueKind.True => [1], JsonValueKind.False => [0], _ => throw new FormatException("must be true or false") };
            case 2 or 9:
                return Basic.Unsigned(json.ValueKind == JsonValueKind.Number && json.TryGetUInt64(out var u) ? u : throw new FormatException("must be a whole number, 0 or more"));
            case 3:
                return Basic.Signed(json.ValueKind == JsonValueKind.Number && json.TryGetInt64(out var i) ? i : throw new FormatException("must be a whole number"));
            case 4:
                var f = (float)Number(json);
                return float.IsFinite(f) || json.ValueKind == JsonValueKind.String ? Basic.Real(f) : throw new FormatException("is too large for this data type");
            case 5: return Basic.Double(Number(json));
            case 6:
                try { return Convert.FromHexString(String(json)); }
                catch (FormatException) { throw new FormatException("must be bytes in hex, such as \"0AFF\""); }
            case 7: return Basic.Text(String(json), characterSet);
            case 8: return Basic.Bits(String(json));
            case 10: return Basic.Date(String(json));
            case 11: return Basic.Time(String(json));
            case 12: return Basic.ObjectId(String(json));
            default: throw new FormatException("cannot be edited");
        }

        static double Number(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Number when e.TryGetDouble(out var d) && double.IsFinite(d) => d,
            JsonValueKind.String when e.GetString() is "NaN" => double.NaN,
            JsonValueKind.String when e.GetString() is "Infinity" => double.PositiveInfinity,
            JsonValueKind.String when e.GetString() is "-Infinity" => double.NegativeInfinity,
            _ => throw new FormatException("must be a number"),
        };
    }

    protected static string String(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw new FormatException("must be text in double quotes");
}

/// <summary>A whole number with limits.</summary>
internal sealed class Limited(uint low, uint high) : Primitive(2)
{
    protected override byte[] ToData(JsonElement json, byte characterSet) =>
        json.ValueKind == JsonValueKind.Number && json.TryGetUInt32(out var n) && n >= low && n <= high
            ? Basic.Unsigned(n) : throw new FormatException($"must be a whole number from {low} to {high}");
}

/// <summary>A property, shown by its standard name.</summary>
internal sealed class PropertyIdentifier() : Primitive(9)
{
    private static readonly Lazy<Dictionary<string, uint>> Numbers = new(() =>
        Enum.GetValues<BacnetPropertyIds>().Select(p => (uint)p).Where(p => p <= 4194303).Distinct().ToDictionary(Name, p => p));

    public static string Name(uint id) => Enum.IsDefined((BacnetPropertyIds)id) ? ValueText.PropertyName(id).Replace(' ', '-') : $"property-{id}";

    protected override JsonNode? FromData(byte[] d)
    {
        var id = (uint)Basic.Unsigned(d);
        return Enum.IsDefined((BacnetPropertyIds)id) ? Name(id) : id;
    }

    protected override byte[] ToData(JsonElement json, byte characterSet)
    {
        if (json.ValueKind == JsonValueKind.Number && json.TryGetUInt32(out var n) && n <= 4194303) return Basic.Unsigned(n);
        var name = json.ValueKind == JsonValueKind.String ? json.GetString()! : "";
        return Numbers.Value.TryGetValue(name.Trim().ToLowerInvariant(), out n) ? Basic.Unsigned(n)
            : throw new FormatException("must be a property name such as \"present-value\", or its number");
    }
}

/// <summary>A fixed set of flags, shown as a list of those that are set.</summary>
internal sealed class Flags(params string[] names) : Primitive(8)
{
    protected override JsonNode? FromData(byte[] d)
    {
        var bits = Basic.Bits(d);
        if (bits.Length != names.Length) throw TagReader.Bad();
        return new JsonArray([.. names.Where((_, i) => bits[i] == '1').Select(n => JsonValue.Create(n))]);
    }

    protected override byte[] ToData(JsonElement json, byte characterSet)
    {
        var choices = string.Join(", ", names);
        if (json.ValueKind != JsonValueKind.Array) throw new FormatException($"must be a list of any of {choices}");
        var set = json.EnumerateArray().Select(e => String(e)).ToList();
        if (set.FirstOrDefault(s => !names.Contains(s)) is { } wrong) throw new FormatException($"\"{wrong}\" is not one of {choices}");
        if (set.Distinct().Count() != set.Count) throw new FormatException("lists the same item twice");
        return Basic.Bits(string.Concat(names.Select(n => set.Contains(n) ? '1' : '0')));
    }
}

/// <summary>Which days in which weeks of which months, for a repeating calendar entry.</summary>
internal sealed class WeekAndDay() : Primitive(6)
{
    private static readonly string[] Keys = ["month", "week", "day"];
    private static readonly string[] Days = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    protected override JsonNode? FromData(byte[] d)
    {
        if (d.Length != 3 || d[0] is 0 or (> 14 and < 255) || d[1] is 0 or (> 9 and < 255) || d[2] is 0 or (> 7 and < 255)) throw TagReader.Bad();
        return new JsonObject
        {
            ["month"] = d[0] switch { 255 => "*", 13 => "odd", 14 => "even", _ => (JsonNode)(int)d[0] },
            ["week"] = d[1] switch { 255 => "*", 6 => "last", _ => (JsonNode)(int)d[1] },
            ["day"] = d[2] == 255 ? "*" : Days[d[2] - 1],
        };
    }

    public override void Write(JsonElement json, TagWriter w, string path, int? tag = null)
    {
        Expect(json, path, Keys, Keys);
        byte Get(string key, int high, string help, params (string, byte)[] words)
        {
            var e = json.GetProperty(key);
            if (e.ValueKind == JsonValueKind.Number && e.TryGetByte(out var n) && n >= 1 && n <= high) return n;
            if (e.ValueKind == JsonValueKind.String)
                foreach (var (word, value) in words) if (e.GetString() == word) return value;
            throw new StructureException(Join(path, key), $"must be {help}");
        }
        w.Primitive(6, tag,
        [
            Get("month", 12, "1 to 12, \"odd\", \"even\" or \"*\"", ("*", 255), ("odd", 13), ("even", 14)),
            // 1 is days 1 to 7, and so on. 6 is the last seven days, and 7 to 9 the sevens before those.
            Get("week", 9, "1 to 5, \"last\" or \"*\"", ("*", 255), ("last", 6)),
            Get("day", 0, "mon, tue, wed, thu, fri, sat, sun or \"*\", in quotes", [("*", 255), .. Days.Select((d, i) => (d, (byte)(i + 1)))]),
        ]);
    }
}

/// <summary>A basic value of any type. The type is kept beside it, as in { "real": 21.5 }.</summary>
internal sealed class AnyPrimitive : Shape
{
    private static readonly Primitive[] Types = [.. Enumerable.Range(0, Primitive.Names.Length).Select(i => new Primitive(i))];
    private static readonly string Help = "must be null or a value with its type, such as { \"real\": 21.5 }. Types: " + string.Join(", ", Primitive.Names.Skip(1));

    public override JsonNode? Read(TagReader r, int? tag = null) => Wrapped(r, tag, () =>
    {
        var t = r.Peek();
        if (t.Context || t.Number >= Types.Length) throw TagReader.Bad();
        var value = Types[t.Number].Read(r);
        return t.Number == 0 ? null : new JsonObject { [Primitive.Names[t.Number]] = value };
    });

    public override void Write(JsonElement json, TagWriter w, string path, int? tag = null) => Wrapped(w, tag, () =>
    {
        if (json.ValueKind == JsonValueKind.Null) { Types[0].Write(json, w, path); return; }
        if (json.ValueKind != JsonValueKind.Object || json.EnumerateObject().Count() != 1) throw new StructureException(path, Help);
        var p = json.EnumerateObject().First();
        var type = Array.IndexOf(Primitive.Names, p.Name);
        if (type < 1) throw new StructureException(path, Help);
        Types[type].Write(p.Value, w, Join(path, p.Name));
    });
}

internal sealed record Field(string Name, int? Tag, Shape Shape, bool Optional = false);

internal sealed class Sequence(params Field[] fields) : Shape
{
    public override JsonNode? Read(TagReader r, int? tag = null) => Wrapped<JsonNode?>(r, tag, () =>
    {
        var result = new JsonObject();
        foreach (var f in fields)
        {
            if (f.Optional && !(r.IsContext(f.Tag!.Value) || r.IsOpening(f.Tag.Value))) continue;
            result[f.Name] = f.Shape.Read(r, f.Tag);
        }
        return result;
    });

    public override void Write(JsonElement json, TagWriter w, string path, int? tag = null)
    {
        Expect(json, path, [.. fields.Select(f => f.Name)], [.. fields.Where(f => !f.Optional).Select(f => f.Name)]);
        Wrapped(w, tag, () =>
        {
            foreach (var f in fields)
                if (json.TryGetProperty(f.Name, out var value)) f.Shape.Write(value, w, Join(path, f.Name), f.Tag);
        });
    }
}

/// <summary>Exactly one of several alternatives, shown as an object with one entry.</summary>
internal sealed class Choice(params Field[] options) : Shape
{
    public override JsonNode? Read(TagReader r, int? tag = null) => Wrapped<JsonNode?>(r, tag, () =>
    {
        var option = options.FirstOrDefault(o => r.IsContext(o.Tag!.Value) || r.IsOpening(o.Tag.Value)) ?? throw TagReader.Bad();
        return new JsonObject { [option.Name] = option.Shape.Read(r, option.Tag) };
    });

    public override void Write(JsonElement json, TagWriter w, string path, int? tag = null)
    {
        Expect(json, path, [.. options.Select(o => o.Name)], []);
        if (json.EnumerateObject().Count() != 1) throw new StructureException(path, $"must have exactly one of {string.Join(", ", options.Select(o => o.Name))}");
        var p = json.EnumerateObject().First();
        var option = options.First(o => o.Name == p.Name);
        Wrapped(w, tag, () => option.Shape.Write(p.Value, w, Join(path, p.Name), option.Tag));
    }
}

/// <summary>Any number of the same thing. A BACnet array can also be reached one element at a time.</summary>
internal sealed class ListOf(Shape item, bool array = false) : Shape
{
    public override Shape? Element => array ? item : null;

    public override JsonNode? Read(TagReader r, int? tag = null) => Wrapped<JsonNode?>(r, tag, () =>
    {
        var result = new JsonArray();
        while (!r.AtEnd && !r.AtClosing) result.Add(item.Read(r));
        return result;
    });

    public override void Write(JsonElement json, TagWriter w, string path, int? tag = null) => Wrapped(w, tag, () =>
    {
        var n = 0;
        foreach (var e in Items(json, path)) item.Write(e, w, Join(path, $"entry {++n}"));
    });
}

/// <summary>An array with a fixed number of elements that each have a name, such as the days of the week.</summary>
internal sealed class Named(Shape item, int? itemTag, params string[] names) : Shape
{
    public override Shape? Element => new Tagged(item, itemTag);

    public override JsonNode? Read(TagReader r, int? tag = null) => Wrapped<JsonNode?>(r, tag, () =>
    {
        var result = new JsonObject();
        foreach (var n in names) result[n] = item.Read(r, itemTag);
        return result;
    });

    public override void Write(JsonElement json, TagWriter w, string path, int? tag = null)
    {
        Expect(json, path, names, names);
        Wrapped(w, tag, () => { foreach (var n in names) item.Write(json.GetProperty(n), w, Join(path, n), itemTag); });
    }

    private sealed class Tagged(Shape inner, int? innerTag) : Shape
    {
        public override JsonNode? Read(TagReader r, int? tag = null) => inner.Read(r, innerTag);
        public override void Write(JsonElement json, TagWriter w, string path, int? tag = null) => inner.Write(json, w, path, innerTag);
    }
}

/// <summary>
/// Data whose meaning is not known, kept tag by tag: { "real": 1 } for values that carry their type,
/// { "[2]": "0A" } for bytes under a context tag, and { "[2]": [ ... ] } for a group under one.
/// </summary>
internal sealed class AsEncoded : Shape
{
    private static readonly AnyPrimitive Any = new();

    public override JsonNode? Read(TagReader r, int? tag = null) => Wrapped<JsonNode?>(r, tag, () =>
    {
        var result = new JsonArray();
        while (!r.AtEnd && !r.AtClosing)
        {
            var t = r.Peek();
            if (!t.Context) { result.Add(Any.Read(r)); continue; }
            r.Header();
            var key = $"[{t.Number}]";
            if (!t.Opening) { result.Add(new JsonObject { [key] = Convert.ToHexString(r.Take(t)) }); continue; }
            var inner = Read(r);
            r.Close(t.Number);
            result.Add(new JsonObject { [key] = inner });
        }
        return result;
    });

    public override void Write(JsonElement json, TagWriter w, string path, int? tag = null) => Wrapped(w, tag, () =>
    {
        var n = 0;
        foreach (var e in Items(json, path))
        {
            var here = Join(path, $"entry {++n}");
            if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Count() != 1 || !e.EnumerateObject().First().Name.StartsWith('['))
            {
                Any.Write(e, w, here);
                continue;
            }
            var p = e.EnumerateObject().First();
            if (!p.Name.EndsWith(']') || !byte.TryParse(p.Name.AsSpan(1, p.Name.Length - 2), out var number) || number > 254)
                throw new StructureException(here, "tag numbers must look like \"[2]\"");
            here = Join(here, p.Name);
            if (p.Value.ValueKind == JsonValueKind.Array) { w.Open(number); Write(p.Value, w, here); w.Close(number); continue; }
            try { w.Primitive(6, number, Convert.FromHexString(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : "x")); }
            catch (FormatException) { throw new StructureException(here, "must be bytes in hex, such as \"0A\", or a list in [ ] brackets"); }
        }
    });
}

/// <summary>Which structure each property has.</summary>
internal static class Structures
{
    private static readonly Shape Any = new AnyPrimitive(), Real = new Primitive(4), Text = new Primitive(7), Date = new Primitive(10),
        Time = new Primitive(11), Object = new Primitive(12), Unsigned = new Limited(0, uint.MaxValue), Bool = new Primitive(1), Priority = new Limited(1, 16),
        Property = new PropertyIdentifier(), Enumerated = new Primitive(9), BitString = new Primitive(8), Transitions = new Flags("to-offnormal", "to-fault", "to-normal");

    private static readonly Shape
        DateRange = new Sequence(new("start", null, Date), new("end", null, Date)),
        DateAndTime = new Sequence(new("date", null, Date), new("time", null, Time)),
        TimeValues = new ListOf(new Sequence(new("time", null, Time), new("value", null, Any))),
        CalendarEntry = new Choice(new("date", 0, Date), new("date-range", 1, DateRange), new("week-and-day", 2, new WeekAndDay())),
        SpecialEvent = new Sequence(new("when", null, new WhenShape()), new("times", 2, TimeValues), new("priority", 3, Priority)),
        ObjectReference = new Sequence(new("object", 0, Object), new("property", 1, Property), new("array-index", 2, Unsigned, true)),
        DeviceReference = new Sequence(new("object", 0, Object), new("property", 1, Property), new("array-index", 2, Unsigned, true), new("device", 3, Object, true)),
        Recipient = new Choice(new("device", 0, Object),
            new("address", 1, new Sequence(new("network", null, new Limited(0, 65535)), new("mac-address", null, new Primitive(6))))),
        Destination = new Sequence(
            new("valid-days", null, new Flags("monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday")),
            new("from-time", null, Time), new("to-time", null, Time), new("recipient", null, Recipient),
            new("process-identifier", null, Unsigned), new("issue-confirmed-notifications", null, Bool), new("transitions", null, Transitions)),
        Command = new Sequence(new("device", 0, Object, true), new("object", 1, Object), new("property", 2, Property), new("array-index", 3, Unsigned, true),
            new("value", 4, new AsEncoded()), new("priority", 5, Priority, true), new("post-delay", 6, Unsigned, true),
            new("quit-on-failure", 7, Bool), new("write-successful", 8, Bool)),
        // The everyday alarm types. An event enrolment using another is shown as encoded instead.
        PropertyState = new Choice(new("boolean-value", 0, Bool), new("binary-value", 1, Enumerated), new("reliability", 7, Enumerated),
            new("event-state", 8, Enumerated), new("unsigned-value", 11, Unsigned)),
        EventParameters = new Choice(
            new("change-of-bitstring", 0, new Sequence(new("time-delay", 0, Unsigned), new("bitmask", 1, BitString), new("values", 2, new ListOf(BitString)))),
            new("change-of-state", 1, new Sequence(new("time-delay", 0, Unsigned), new("values", 1, new ListOf(PropertyState)))),
            new("change-of-value", 2, new Sequence(new("time-delay", 0, Unsigned), new("criteria", 1, new Choice(new("bitmask", 0, BitString), new("increment", 1, Real))))),
            new("command-failure", 3, new Sequence(new("time-delay", 0, Unsigned), new("feedback", 1, DeviceReference))),
            new("floating-limit", 4, new Sequence(new("time-delay", 0, Unsigned), new("setpoint", 1, DeviceReference),
                new("low-diff-limit", 2, Real), new("high-diff-limit", 3, Real), new("deadband", 4, Real))),
            new("out-of-range", 5, new Sequence(new("time-delay", 0, Unsigned), new("low-limit", 1, Real), new("high-limit", 2, Real), new("deadband", 3, Real))),
            new("buffer-ready", 10, new Sequence(new("notification-threshold", 0, Unsigned), new("previous-notification-count", 1, Unsigned))),
            new("unsigned-range", 11, new Sequence(new("time-delay", 0, Unsigned), new("low-limit", 1, Unsigned), new("high-limit", 2, Unsigned))));

    /// <summary>The properties shown together when a whole object is edited. Empty if it has nothing complex.</summary>
    public static uint[] PropertiesFor(BacnetObjectTypes type) => type switch
    {
        BacnetObjectTypes.OBJECT_SCHEDULE => [32, 123, 38, 174, 54, 88],
        BacnetObjectTypes.OBJECT_CALENDAR => [23],
        BacnetObjectTypes.OBJECT_NOTIFICATION_CLASS => [86, 1, 102],
        BacnetObjectTypes.OBJECT_EVENT_ENROLLMENT => [78, 83, 35],
        BacnetObjectTypes.OBJECT_COMMAND => [2],
        BacnetObjectTypes.OBJECT_LOOP => [60, 19, 109],
        BacnetObjectTypes.OBJECT_GROUP => [53],
        BacnetObjectTypes.OBJECT_TRENDLOG or BacnetObjectTypes.OBJECT_TREND_LOG_MULTIPLE => [132, 142, 143],
        BacnetObjectTypes.OBJECT_STRUCTURED_VIEW => [211, 210],
        BacnetObjectTypes.OBJECT_MULTI_STATE_INPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_OUTPUT or BacnetObjectTypes.OBJECT_MULTI_STATE_VALUE => [110],
        _ => [],
    };

    public static Shape For(BacnetObjectTypes type, uint property) => Known(type, property) ?? new AsEncoded();

    public static Shape? Known(BacnetObjectTypes type, uint property) => (property, (uint)type) switch
    {
        (1 or 35, _) => Transitions,
        (2, 7) => new ListOf(new Sequence(new Field("actions", 0, new ListOf(Command))), true),
        (19 or 60, 12) => ObjectReference,
        (23, 6) => new ListOf(CalendarEntry),
        (32, 17) => DateRange,
        (38, 17) => new ListOf(SpecialEvent, true),
        (52, _) => new Flags("low-limit", "high-limit"),
        (54, 17) => new ListOf(DeviceReference),
        (78, 9) => DeviceReference,
        (83, 9) => EventParameters,
        (86, 15) => new Named(new Limited(0, 255), null, "to-offnormal", "to-fault", "to-normal"),
        (88, 17) => Priority,
        (102, 15) => new ListOf(Destination),
        (109, 12) => new Sequence(new Field("reference", 0, ObjectReference, true)),
        (110, 13 or 14 or 19) or (210, 29) => new ListOf(Text, true),
        (116 or 202 or 206, 8) => new ListOf(Recipient),
        (123, 17) => new Named(TimeValues, 0, "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"),
        (132, 20) => DeviceReference,
        (132, 27) => new ListOf(DeviceReference, true),
        (142 or 143, 20 or 27) => DateAndTime,
        (174, 17) => Any,
        (211, 29) => new ListOf(new Sequence(new("device", 0, Object, true), new("object", 1, Object)), true),
        _ => null,
    };

    /// <summary>
    /// When an exception applies. The standard nests dates one level deeper than a calendar object, which
    /// is not useful to read, so all four kinds are offered side by side.
    /// </summary>
    private sealed class WhenShape : Shape
    {
        private static readonly string[] Names = ["date", "date-range", "week-and-day", "calendar"];

        public override JsonNode? Read(TagReader r, int? tag = null) =>
            r.IsOpening(0) ? CalendarEntry.Read(r, 0) : new JsonObject { ["calendar"] = Object.Read(r, 1) };

        public override void Write(JsonElement json, TagWriter w, string path, int? tag = null)
        {
            Expect(json, path, Names, []);
            if (json.EnumerateObject().Count() != 1) throw new StructureException(path, $"must have exactly one of {string.Join(", ", Names)}");
            if (json.TryGetProperty("calendar", out var calendar)) Object.Write(calendar, w, Join(path, "calendar"), 1);
            else CalendarEntry.Write(json, w, path, 0);
        }
    }
}
