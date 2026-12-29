using System.Globalization;
using System.IO.BACnet;
using System.IO.BACnet.Base;

namespace BacnetBrowser.Core;

/// <summary>Turns BACnet values into display text, and typed text back into BACnet values.</summary>
public static class ValueText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ---- names ----

    public static string PropertyName(uint id)
    {
        var p = (BacnetPropertyIds)id;
        return Enum.IsDefined(p) ? Words(p.ToString(), "PROP_", ' ') : $"proprietary {id}";
    }

    public static string ObjectTypeName(BacnetObjectTypes type) => Enum.IsDefined(type)
        ? Inv.TextInfo.ToTitleCase(Words(type.ToString(), "OBJECT_", ' '))
        : $"Proprietary {(uint)type}";

    public static string ObjectName(BacnetObjectId id) => $"{ObjectTypeName(id.type)} {id.instance}";

    private static string Words(string name, string prefix, char separator) =>
        (name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name)
        .ToLowerInvariant().Replace('_', separator);

    // ---- formatting ----

    public static string Format(BacnetObjectTypes objectType, uint propertyId, IReadOnlyList<BacnetValue> values)
    {
        if (values.Count == 1) return FormatOne(objectType, propertyId, values[0]);
        return "{" + string.Join(",", values.Select(v => FormatOne(objectType, propertyId, v))) + "}";
    }

    private static string FormatOne(BacnetObjectTypes objectType, uint propertyId, BacnetValue v)
    {
        switch (v.Value)
        {
            case null: return v.Tag == BacnetApplicationTags.BACNET_APPLICATION_TAG_EMPTYLIST ? "{}" : "Null";
            case bool b: return b ? "TRUE" : "FALSE";
            case float f: return f.ToString("0.000000", Inv);
            case double d: return d.ToString("0.000000######", Inv);
            case string s: return $"\"{s}\"";
            case byte[] bytes: return Convert.ToHexString(bytes);
            case BacnetObjectId id: return ObjectName(id);
            case BacnetBitString bits:
                return "{" + string.Join(",", Enumerable.Range(0, bits.bits_used)
                    .Select(i => bits.GetBit((byte)i) ? "true" : "false")) + "}";
            case BacnetError e: return ErrorText(e.error_class, e.error_code);
            case BacnetGenericTime stamp: return TimeStamp(stamp);
            case DateTime t:
                return v.Tag switch
                {
                    BacnetApplicationTags.BACNET_APPLICATION_TAG_DATE => t.Year <= 1 ? "****-**-**" : t.ToString("yyyy-MM-dd", Inv),
                    BacnetApplicationTags.BACNET_APPLICATION_TAG_TIME => t.ToString("HH:mm:ss.ff", Inv),
                    _ => t.Year <= 1 ? "unspecified" : t.ToString("yyyy-MM-dd HH:mm:ss", Inv),
                };
            case System.Collections.IEnumerable list:
                return "{" + string.Join(",", list.Cast<object?>()
                    .Select(x => x is BacnetValue bv ? FormatOne(objectType, propertyId, bv) : Convert.ToString(x, Inv))) + "}";
        }

        if (v.Tag == BacnetApplicationTags.BACNET_APPLICATION_TAG_ENUMERATED)
        {
            var number = Convert.ToUInt32(v.Value, Inv);
            return EnumName(objectType, propertyId, number) ?? number.ToString(Inv);
        }
        return Convert.ToString(v.Value, Inv) ?? "";
    }

    private static string TimeStamp(BacnetGenericTime stamp) => stamp switch
    {
        { Tag: BacnetTimestampTags.TIME_STAMP_SEQUENCE } => $"sequence {stamp.Sequence}",
        { PartialTime: { } partial } => partial.ToString()!,
        { Tag: BacnetTimestampTags.TIME_STAMP_TIME } => stamp.Time.ToString("HH:mm:ss.ff", Inv),
        _ => stamp.Time.Year <= 1 ? "unspecified" : stamp.Time.ToString("yyyy-MM-dd HH:mm:ss", Inv),
    };

    private static string? Pick(uint value, params string[] names) => value < names.Length ? names[value] : null;

    private static string? EnumName(BacnetObjectTypes objectType, uint propertyId, uint value)
    {
        switch ((BacnetPropertyIds)propertyId)
        {
            case BacnetPropertyIds.PROP_OBJECT_TYPE: return ObjectTypeName((BacnetObjectTypes)value);
            case BacnetPropertyIds.PROP_UNITS:
            case BacnetPropertyIds.PROP_OUTPUT_UNITS:
            case BacnetPropertyIds.PROP_CONTROLLED_VARIABLE_UNITS: return Name<BacnetUnitsId>(value, "UNITS_");
            case BacnetPropertyIds.PROP_EVENT_STATE: return Name<BacnetEventStates>(value, "EVENT_STATE_");
            case BacnetPropertyIds.PROP_RELIABILITY: return Name<BacnetReliability>(value, "RELIABILITY_");
            case BacnetPropertyIds.PROP_SYSTEM_STATUS: return Name<BacnetDeviceStatus>(value, "");
            case BacnetPropertyIds.PROP_SEGMENTATION_SUPPORTED: return Name<BacnetSegmentations>(value, "SEGMENTATION_");
            case BacnetPropertyIds.PROP_POLARITY: return Name<BacnetPolarity>(value, "POLARITY_");
            case BacnetPropertyIds.PROP_NOTIFY_TYPE: return Name<BacnetNotifyTypes>(value, "NOTIFY_");
            case BacnetPropertyIds.PROP_NODE_TYPE: return Name<BacnetNodeTypes>(value, "NT_");
            case BacnetPropertyIds.PROP_PROGRAM_STATE: return Name<BacnetProgramState>(value, "PROGRAM_STATE_");
            case BacnetPropertyIds.PROP_LAST_RESTART_REASON: return Name<BacnetRestartReason>(value, "");
            case BacnetPropertyIds.PROP_ACTION: return Pick(value, "direct", "reverse");
            case BacnetPropertyIds.PROP_FILE_ACCESS_METHOD: return Pick(value, "record-access", "stream-access");
            case BacnetPropertyIds.PROP_LOGGING_TYPE: return Pick(value, "polled", "cov", "triggered");
            case BacnetPropertyIds.PROP_REASON_FOR_HALT: return Pick(value, "normal", "load-failed", "internal", "program", "other");
            case BacnetPropertyIds.PROP_BACKUP_AND_RESTORE_STATE:
                return Pick(value, "idle", "preparing-for-backup", "preparing-for-restore", "performing-a-backup", "performing-a-restore", "backup-failure", "restore-failure");
            case BacnetPropertyIds.PROP_PRESENT_VALUE:
            case BacnetPropertyIds.PROP_RELINQUISH_DEFAULT:
            case BacnetPropertyIds.PROP_PRIORITY_ARRAY:
            case BacnetPropertyIds.PROP_FEEDBACK_VALUE:
            case BacnetPropertyIds.PROP_ALARM_VALUE:
                return objectType is BacnetObjectTypes.OBJECT_BINARY_INPUT or BacnetObjectTypes.OBJECT_BINARY_OUTPUT
                    or BacnetObjectTypes.OBJECT_BINARY_VALUE
                    ? value switch { 0 => "inactive", 1 => "active", _ => null } : null;
            default: return null;
        }
    }

    private static string? Name<T>(uint value, string prefix) where T : struct, Enum
    {
        var e = (T)Enum.ToObject(typeof(T), value);
        // The size check matters for byte-backed enums, where a large number would otherwise wrap round.
        return Enum.IsDefined(e) && Convert.ToUInt32(e, Inv) == value ? Words(e.ToString(), prefix, '-') : null;
    }

    public static string ErrorText(BacnetErrorClasses errorClass, BacnetErrorCodes errorCode) =>
        $"{Words(errorClass.ToString(), "ERROR_CLASS_", ' ')}: {Words(errorCode.ToString(), "ERROR_CODE_", ' ')}";

    // ---- typed text back to values ----

    /// <summary>Data types offered on the Write window, in the order they are listed.</summary>
    public static IReadOnlyList<BacnetApplicationTags> WritableTags { get; } =
    [
        BacnetApplicationTags.BACNET_APPLICATION_TAG_NULL,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_BOOLEAN,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_UNSIGNED_INT,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_SIGNED_INT,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_REAL,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_DOUBLE,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_OCTET_STRING,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_CHARACTER_STRING,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_BIT_STRING,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_ENUMERATED,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_DATE,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_TIME,
        BacnetApplicationTags.BACNET_APPLICATION_TAG_OBJECT_ID,
    ];

    public static string TagName(BacnetApplicationTags tag) =>
        Inv.TextInfo.ToTitleCase(Words(tag.ToString(), "BACNET_APPLICATION_TAG_", ' '));

    /// <summary>Text to start editing from. Unlike <see cref="Format"/>, <see cref="Parse"/> can read it back.</summary>
    public static string EditText(BacnetValue v) => v.Value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        BacnetBitString bits => bits.ToString(),
        BacnetObjectId id => $"{(uint)id.type}:{id.instance}",
        byte[] bytes => Convert.ToHexString(bytes),
        DateTime t when v.Tag == BacnetApplicationTags.BACNET_APPLICATION_TAG_DATE => t.ToString("yyyy-MM-dd", Inv),
        DateTime t when v.Tag == BacnetApplicationTags.BACNET_APPLICATION_TAG_TIME => t.ToString("HH:mm:ss.ff", Inv),
        _ when v.Tag == BacnetApplicationTags.BACNET_APPLICATION_TAG_ENUMERATED => Convert.ToUInt32(v.Value, Inv).ToString(Inv),
        _ => Convert.ToString(v.Value, Inv) ?? "",
    };

    /// <exception cref="FormatException">The text does not suit the chosen data type.</exception>
    public static BacnetValue Parse(BacnetApplicationTags tag, string text)
    {
        var t = text.Trim();
        object? value = tag switch
        {
            BacnetApplicationTags.BACNET_APPLICATION_TAG_NULL => null,
            BacnetApplicationTags.BACNET_APPLICATION_TAG_BOOLEAN => t.ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw new FormatException("Enter true or false."),
            },
            BacnetApplicationTags.BACNET_APPLICATION_TAG_UNSIGNED_INT or BacnetApplicationTags.BACNET_APPLICATION_TAG_ENUMERATED =>
                uint.TryParse(t, NumberStyles.None, Inv, out var u) ? u : throw new FormatException("Enter a whole number, 0 or more."),
            BacnetApplicationTags.BACNET_APPLICATION_TAG_SIGNED_INT =>
                int.TryParse(t, NumberStyles.AllowLeadingSign, Inv, out var i) ? i : throw new FormatException("Enter a whole number."),
            BacnetApplicationTags.BACNET_APPLICATION_TAG_REAL =>
                float.TryParse(t, NumberStyles.Float, Inv, out var f) && float.IsFinite(f) ? f : throw new FormatException("Enter a number, using a full stop for decimals."),
            BacnetApplicationTags.BACNET_APPLICATION_TAG_DOUBLE =>
                double.TryParse(t, NumberStyles.Float, Inv, out var d) && double.IsFinite(d) ? d : throw new FormatException("Enter a number, using a full stop for decimals."),
            BacnetApplicationTags.BACNET_APPLICATION_TAG_CHARACTER_STRING => text,
            BacnetApplicationTags.BACNET_APPLICATION_TAG_OCTET_STRING => ParseHex(t),
            BacnetApplicationTags.BACNET_APPLICATION_TAG_BIT_STRING =>
                t.Length is > 0 and <= 112 && t.All(c => c is '0' or '1') ? BacnetBitString.Parse(t) : throw new FormatException("Enter bits as 0s and 1s, for example 0100."),
            BacnetApplicationTags.BACNET_APPLICATION_TAG_DATE =>
                DateTime.TryParseExact(t, "yyyy-MM-dd", Inv, DateTimeStyles.None, out var date) && date.Year is >= 1900 and <= 2154
                    ? date : throw new FormatException("Enter a date as YYYY-MM-DD."),
            BacnetApplicationTags.BACNET_APPLICATION_TAG_TIME => ParseTime(t),
            BacnetApplicationTags.BACNET_APPLICATION_TAG_OBJECT_ID => ParseObjectId(t),
            _ => throw new FormatException("That data type cannot be written yet."),
        };
        return new BacnetValue(tag, value);
    }

    private static byte[] ParseHex(string t)
    {
        try { return Convert.FromHexString(t.Replace(" ", "")); }
        catch (FormatException) { throw new FormatException("Enter bytes in hex, for example 0A FF."); }
    }

    private static BacnetTime ParseTime(string t)
    {
        string[] formats = ["HH:mm", "HH:mm:ss", "HH:mm:ss.ff"];
        return DateTime.TryParseExact(t, formats, Inv, DateTimeStyles.None, out var time)
            ? new BacnetTime(time.TimeOfDay)
            : throw new FormatException("Enter a time as HH:MM or HH:MM:SS.");
    }

    private static BacnetObjectId ParseObjectId(string t)
    {
        var parts = t.Split([':', ','], StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && uint.TryParse(parts[0], out var type) && type <= 1023
            && uint.TryParse(parts[1], out var instance) && instance <= 4194303)
            return new BacnetObjectId((BacnetObjectTypes)type, instance);
        throw new FormatException("Enter object type and instance numbers, for example 0:1 for Analog Input 1.");
    }
}
