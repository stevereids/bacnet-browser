using System.IO.BACnet;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BacnetBrowser.Core;

/// <summary>A property whose edited value differs from the device's.</summary>
public sealed record StructureChange(string Name, uint Property, byte[] Value);

/// <summary>
/// Reads the complex properties of an object as JSON, checks edited JSON, and writes back what changed.
/// A property is only offered in a readable form if that form reproduces the device's data exactly.
/// </summary>
public sealed class StructureEditor(BacnetSession session, DeviceInfo device, BacnetObjectId id, IReadOnlyList<uint> properties, string title)
{
    private sealed record Entry(uint Property, string Name, Shape Shape, byte CharacterSet, byte[] Value, JsonNode? Json);

    private List<Entry> _entries = [];

    public string Title { get; } = title;

    /// <summary>The device's values as last read, laid out for editing.</summary>
    public string Text { get; private set; } = "";

    /// <summary>Properties that could not be shown, with the reason, or empty.</summary>
    public string Skipped { get; private set; } = "";

    public async Task ReadAsync(CancellationToken ct = default)
    {
        var entries = new List<Entry>();
        var skipped = new List<string>();
        foreach (var p in properties)
        {
            var name = PropertyIdentifier.Name(p);
            try
            {
                var shape = Structures.For(id.type, p);
                entries.Add(Decode(p, name, await session.ReadRawAsync(device, id, p, shape.Element is not null, ct), id.type));
            }
            catch (BacnetRequestException e) when (!e.TimedOut) { skipped.Add($"{name} ({e.Message})"); }
            catch (FormatException) { skipped.Add($"{name} (its structure is not supported)"); }
        }
        if (entries.Count == 0) throw new BacnetRequestException($"Nothing here can be edited: {string.Join(", ", skipped)}", false);
        _entries = entries;
        Skipped = skipped.Count == 0 ? "" : $"Not available: {string.Join(", ", skipped)}";
        Text = Format();
    }

    private string Format() => JsonText.Format(new JsonObject(_entries.Select(e => KeyValuePair.Create(e.Name, e.Json?.DeepClone()))));

    /// <exception cref="FormatException">The value cannot be reproduced exactly, so it is not safe to edit.</exception>
    private static Entry Decode(uint property, string name, byte[] value, BacnetObjectTypes type)
    {
        Shape[] shapes = Structures.Known(type, property) is { } known ? [known, new AsEncoded()] : [new AsEncoded()];
        foreach (var shape in shapes)
        {
            try
            {
                var reader = new TagReader(value);
                var json = shape.Read(reader);
                if (!reader.AtEnd) continue;
                var entry = new Entry(property, name, shape, reader.CharacterSet, value, json);
                using var copy = JsonText.Parse(json?.ToJsonString() ?? "null");
                if (Encode(entry, copy.RootElement).AsSpan().SequenceEqual(value)) return entry;
            }
            catch (Exception e) when (e is FormatException or StructureException or OverflowException or InvalidOperationException) { /* try the next form */ }
        }
        throw new FormatException();
    }

    private static byte[] Encode(Entry entry, JsonElement json)
    {
        var writer = new TagWriter { CharacterSet = entry.CharacterSet };
        entry.Shape.Write(json, writer, entry.Name);
        return writer.ToArray();
    }

    /// <summary>Checks the whole text and returns what differs from the device.</summary>
    /// <exception cref="StructureException">Something is wrong. The message says what and where.</exception>
    public IReadOnlyList<StructureChange> Check(string text)
    {
        using var json = JsonText.Parse(text);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new StructureException("", "The text must start with { and end with }");
        foreach (var p in root.EnumerateObject())
            if (_entries.All(e => e.Name != p.Name)) throw new StructureException("", $"\"{p.Name}\" is not one of the properties being edited");

        var changes = new List<StructureChange>();
        foreach (var e in _entries)
        {
            if (!root.TryGetProperty(e.Name, out var value)) throw new StructureException("", $"\"{e.Name}\" is missing");
            var bytes = Encode(e, value);
            if (!bytes.AsSpan().SequenceEqual(e.Value)) changes.Add(new StructureChange(e.Name, e.Property, bytes));
        }
        return changes;
    }

    /// <summary>
    /// Writes the changes, then reads everything again. Returns what to tell the person. If the device
    /// refuses one, those already written stay written and the exception says so.
    /// </summary>
    public async Task<string> WriteAsync(IReadOnlyList<StructureChange> changes, CancellationToken ct = default)
    {
        var done = new List<string>();
        foreach (var change in changes)
        {
            try
            {
                await WriteOneAsync(change, ct);
            }
            catch (BacnetRequestException e)
            {
                var earlier = done.Count == 0 ? "" : $"{string.Join(", ", done)} was written. ";
                throw new BacnetRequestException($"{earlier}{change.Name} was not: {e.Message}", e.TimedOut);
            }
            done.Add(change.Name);
            // From here on, this is what the device holds.
            var index = _entries.FindIndex(e => e.Property == change.Property);
            _entries[index] = Decode(change.Property, change.Name, change.Value, id.type);
            Text = Format();
        }

        await ReadAsync(ct);
        var different = changes.Where(c => _entries.FirstOrDefault(e => e.Property == c.Property)?.Value.AsSpan().SequenceEqual(c.Value) != true).Select(c => c.Name).ToList();
        return different.Count == 0
            ? $"Written and confirmed: {string.Join(", ", done)}"
            : $"The device accepted {string.Join(", ", done)}, but now holds something different for {string.Join(", ", different)}, shown above";
    }

    private async Task WriteOneAsync(StructureChange change, CancellationToken ct)
    {
        var limit = BacnetSession.MaxWrite(device);
        if (change.Value.Length <= limit)
        {
            await session.WriteRawAsync(device, id, change.Property, null, change.Value, ct);
            return;
        }

        // Too big for one message, but an array can still be written entry by entry.
        var entry = _entries.First(e => e.Property == change.Property);
        if (entry.Shape.Element is { } element)
        {
            List<byte[]> before = Split(element, entry.Value), after = Split(element, change.Value);
            if (after.All(e => e.Length <= limit))
            {
                await WriteEntriesAsync(change.Property, before, after, ct);
                return;
            }
        }
        throw new BacnetRequestException($"it needs {change.Value.Length} bytes and this device takes {limit} at a time.", false);
    }

    private async Task WriteEntriesAsync(uint property, List<byte[]> before, List<byte[]> after, CancellationToken ct)
    {
        // Entry 0 is the number of entries. Growing comes first, to make room, and shrinking last.
        var steps = new List<(string What, uint Index, byte[] Value)>();
        for (var i = 0; i < after.Count; i++)
            if (i >= before.Count || !after[i].AsSpan().SequenceEqual(before[i])) steps.Add(($"entry {i + 1}", (uint)i + 1, after[i]));
        if (before.Count != after.Count)
        {
            var size = new TagWriter();
            size.Primitive(2, null, Basic.Unsigned((ulong)after.Count));
            steps.Insert(after.Count > before.Count ? 0 : steps.Count, ("the number of entries", 0, size.ToArray()));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            try { await session.WriteRawAsync(device, id, property, steps[i].Index, steps[i].Value, ct); }
            catch (BacnetRequestException e)
            {
                var earlier = i == 0 ? "Nothing was changed" : "Earlier parts were written, so use Read Again to see what the device holds now";
                throw new BacnetRequestException($"it is too big for one message, and writing {steps[i].What} failed ({e.Message}). {earlier}", e.TimedOut);
            }
        }
    }

    private static List<byte[]> Split(Shape element, byte[] value)
    {
        var reader = new TagReader(value);
        var parts = new List<byte[]>();
        while (!reader.AtEnd)
        {
            var from = reader.Position;
            element.Read(reader);
            parts.Add(reader.Slice(from));
        }
        return parts;
    }
}
