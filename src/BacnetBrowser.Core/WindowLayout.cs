using System.Text.Json;

namespace BacnetBrowser.Core;

/// <summary>Where the main window was left, kept apart from the BACnet settings.</summary>
public sealed class WindowLayout
{
    public int? X { get; set; }
    public int? Y { get; set; }
    public double Width { get; set; } = 1200;
    public double Height { get; set; } = 720;
    public bool Maximised { get; set; }
    public double TreeWidth { get; set; } = 420;

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(BrowserSettings.DefaultPath)!, "window.json");

    public static WindowLayout Load(string? path = null)
    {
        try
        {
            var layout = JsonSerializer.Deserialize<WindowLayout>(File.ReadAllText(path ?? DefaultPath)) ?? new();
            layout.Width = Math.Clamp(layout.Width, 600, 10000);
            layout.Height = Math.Clamp(layout.Height, 360, 10000);
            layout.TreeWidth = Math.Clamp(layout.TreeWidth, 150, 5000);
            return layout;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* not worth stopping the program closing */ }
    }
}
