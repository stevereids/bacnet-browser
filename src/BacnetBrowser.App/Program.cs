using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace BacnetBrowser.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // --properties <file> uses a shared property names file instead of the user's own.
        var i = Array.IndexOf(args, "--properties");
        if (i >= 0) App.PropertyNamesPath = i + 1 < args.Length ? Path.GetFullPath(args[i + 1]) : "(no file given after --properties)";
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
    }
}

public sealed class App : Application
{
    public static string? PropertyNamesPath { get; set; }

    public override void Initialize()
    {
        Name = "BACnet Browser";
        Styles.Add(new FluentTheme { DensityStyle = DensityStyle.Compact });
        Styles.Add(new Style(x => x.Is<Window>()) { Setters = { new Setter(Window.IconProperty, Look.Icon()) } });
        Resources = Look.Resources();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(PropertyNamesPath);
        base.OnFrameworkInitializationCompleted();
    }
}
