using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BacnetBrowser.Core;

namespace BacnetBrowser.Desktop;

/// <summary>Uploads a trend log and shows its records in a grid, with CSV export.</summary>
public sealed class TrendLogWindow : Window
{
    public static FilePickerFileType CsvFiles { get; } = new("CSV files") { Patterns = ["*.csv"], MimeTypes = ["text/csv"] };

    private readonly Func<IProgress<string>, CancellationToken, Task<TrendLogData>> _read;
    private readonly CancellationTokenSource _closed = new();
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ContentControl _grid = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Button _again = new() { Content = "Upload Again" };
    private readonly Button _export = new() { Content = "Export CSV...", IsEnabled = false };
    private readonly string _name;
    private TrendLogData? _data;

    public TrendLogWindow(string name, Func<IProgress<string>, CancellationToken, Task<TrendLogData>> read)
    {
        _name = name;
        _read = read;
        Title = $"Trend Log  {name}";
        Width = 760;
        Height = 560;
        MinWidth = 420;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _again.Click += async (_, _) => await UploadAsync();
        _export.Click += async (_, _) => await ExportAsync();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _again, _export } };
        DockPanel.SetDock(buttons, Dock.Right);
        var bar = new DockPanel { Margin = new Thickness(12, 8), Children = { buttons, _status } };
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Children = { bar, _grid } };

        Opened += async (_, _) => await UploadAsync();
        Closed += (_, _) => _closed.Cancel();
    }

    private async Task UploadAsync()
    {
        _again.IsEnabled = _export.IsEnabled = false;
        var busy = true;
        _status.Text = "Reading trend log...";
        try
        {
            _data = await _read(new Progress<string>(text => { if (busy) _status.Text = text; }), _closed.Token);
            _grid.Content = BuildGrid(_data);
            _status.Text = _data.Records.Count == 0 ? "The trend log is empty"
                : $"{_data.Records.Count} records, {_data.Records[0].Timestamp} to {_data.Records[^1].Timestamp}";
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { _status.Text = $"Upload failed. {e.Message}"; }
        finally { busy = false; }
        _again.IsEnabled = true;
        _export.IsEnabled = _data is { Records.Count: > 0 };
    }

    private async Task ExportAsync()
    {
        if (_data is not { } data) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export trend log",
            SuggestedFileName = string.Concat(_name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : ' ')).Trim() + ".csv",
            DefaultExtension = "csv",
            FileTypeChoices = [CsvFiles],
        });
        if (file is null) return;
        try
        {
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0); // replacing a longer file must not leave its tail behind
            // The byte order mark lets Excel recognise accented characters.
            await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            await writer.WriteAsync(data.ToCsv());
            _status.Text = $"{data.Records.Count} records exported to {file.Name}";
        }
        catch (Exception e) { _status.Text = $"Export failed. {e.Message}"; }
    }

    private static TableView BuildGrid(TrendLogData data)
    {
        var table = Look.Table(
        [
            Look.Column<TrendRecord>("Record", new GridLength(70), r => r.Number.ToString()),
            Look.Column<TrendRecord>("Timestamp", new GridLength(170), r => r.Timestamp),
            .. data.Columns.Select((name, i) => Look.Column<TrendRecord>(name, new GridLength(150), r => r.Values[i])),
            Look.Column<TrendRecord>("Status", new GridLength(240), r => r.Status),
        ]);
        table.ItemsSource = data.Records;
        return table;
    }
}
