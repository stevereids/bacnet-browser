using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Styling;

namespace BacnetBrowser.Desktop;

/// <summary>Sizes and styles shared by all windows. Change the look of the program here.</summary>
internal static class Look
{
    public const double FontSize = 12;
    public const double SmallFontSize = 11;
    public const double BadgeFontSize = 9;

    /// <summary>Theme settings, including those that make rows closer together than the theme's own.</summary>
    public static ResourceDictionary Resources() => new()
    {
        ["ControlContentThemeFontSize"] = FontSize,
        ["TreeViewItemMinHeight"] = 20.0,
        ["TableViewRowPadding"] = new Thickness(4, 2),
        ["TableViewCellPadding"] = new Thickness(6, 0),
    };

    public static WindowIcon Icon()
    {
        using var stream = typeof(Look).Assembly.GetManifestResourceStream("BacnetBrowser.ico")!;
        return new WindowIcon(stream);
    }

    /// <summary>A table with resizable columns and every other row lightly shaded.</summary>
    public static TableView Table(params TableViewColumn[] columns)
    {
        var table = new TableView { Columns = new AvaloniaList<TableViewColumn>(columns), CanUserResizeColumns = true };
        table.Styles.Add(new Style(x => x.OfType<TableViewRow>().NthChild(2, 0))
        {
            // Translucent grey suits both the light and the dark theme.
            Setters = { new Setter(TemplatedControl.BackgroundProperty, new SolidColorBrush(Color.FromArgb(22, 128, 128, 128))) },
        });
        return table;
    }

    public static TableViewColumn Column<T>(string header, GridLength width, Func<T, string> text, bool wrap = false, Func<T, bool>? faint = null) where T : class => new()
    {
        Header = header,
        Width = width,
        MinWidth = 40,
        CellTemplate = new FuncDataTemplate<T>((row, _) => new TextBlock
        {
            Text = row is null ? "" : text(row),
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            Opacity = row is not null && faint?.Invoke(row) == true ? 0.6 : 1,
        }),
    };
}
