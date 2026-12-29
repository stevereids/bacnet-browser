using System.Text.Json;

namespace BacnetBrowser.Core;

/// <summary>The disclaimer that has to be accepted once before the program is used, and the record of it.</summary>
public static class Disclaimer
{
    /// <summary>Raise this when the wording changes, and everyone is asked to agree again.</summary>
    public const int Version = 1;

    public static IReadOnlyList<(string Heading, string Text)> Sections { get; } =
    [
        ("Disclaimer of warranty",
            "There is no warranty for the program. The author provides the program \"as is\" without warranty of any kind, " +
            "either expressed or implied, including, but not limited to, the implied warranties of merchantability and " +
            "fitness for a particular purpose. The entire risk as to the quality and performance of the program is with you. " +
            "Should the program prove defective, you assume the cost of all necessary servicing, repair or correction."),
        ("Limitation of liability",
            "In no event unless required by applicable law or agreed to in writing will the author be liable to you for " +
            "damages, including any general, special, incidental or consequential damages arising out of the use or " +
            "inability to use the program (including but not limited to loss of data or data being rendered inaccurate or " +
            "losses sustained by you or third parties or a failure of the program to operate with any other programs), even " +
            "if such holder or other party has been advised of the possibility of such damages."),
    ];

    private sealed record Agreement(int Version, DateTime AgreedAt);

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(BrowserSettings.DefaultPath)!, "agreement.json");

    public static bool IsAccepted(string? path = null)
    {
        try { return JsonSerializer.Deserialize<Agreement>(File.ReadAllText(path ?? DefaultPath))?.Version >= Version; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    public static void Accept(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new Agreement(Version, DateTime.Now)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* it will be asked again next time */ }
    }
}
