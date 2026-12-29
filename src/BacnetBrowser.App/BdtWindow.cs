using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using BacnetBrowser.Core;

namespace BacnetBrowser.Desktop;

/// <summary>Reads a BBMD's Broadcast Distribution Table, lets it be edited, and writes it back.</summary>
public sealed class BdtWindow : Window
{
    private const string Columns = "170,90,170,*";

    private readonly BdtEditor _editor;
    private readonly CancellationTokenSource _closed = new();
    private readonly TextBox _address = new() { Width = 180 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _read = new() { Content = "Read" };
    private readonly Button _add = new() { Content = "Add Entry", IsEnabled = false };
    private readonly Button _write = new() { Content = "Write to Device...", IsEnabled = false };
    private readonly ItemsControl _rows;

    public BdtWindow(string device, string address, string? note, BbmdClient client)
    {
        _editor = new BdtEditor(client);
        _address.Text = address;
        Title = $"BBMD Table  {device}";
        Width = 600;
        Height = 440;
        MinWidth = 560;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _read.Click += async (_, _) => await RunAsync("Reading table...", ReadAsync);
        _add.Click += (_, _) => _editor.Rows.Add(new BdtRow());
        _write.Click += async (_, _) => await WriteAsync();

        var top = new StackPanel { Margin = new Thickness(12, 10), Spacing = 6 };
        top.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { new TextBlock { Text = "BBMD address", VerticalAlignment = VerticalAlignment.Center }, _address, _read },
        });
        if (note is not null) top.Children.Add(new TextBlock { Text = note, Opacity = 0.7, FontSize = Look.SmallFontSize, TextWrapping = TextWrapping.Wrap });

        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), Margin = new Thickness(12, 0), Opacity = 0.7 };
        string[] titles = ["IP address", "Port", "Broadcast mask"];
        for (var i = 0; i < titles.Length; i++)
        {
            var title = new TextBlock { Text = titles[i], Margin = new Thickness(4, 2) };
            Grid.SetColumn(title, i);
            heading.Children.Add(title);
        }

        _rows = new ItemsControl { ItemsSource = _editor.Rows, ItemTemplate = new FuncDataTemplate<BdtRow>((row, _) => RowView(row)) };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _add, _write } };
        DockPanel.SetDock(buttons, Dock.Right);
        var bottom = new DockPanel { Margin = new Thickness(12, 10), Children = { buttons, _status } };

        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        Content = new DockPanel { Children = { top, heading, bottom, new ScrollViewer { Content = _rows, Margin = new Thickness(12, 0) } } };

        Opened += async (_, _) => await RunAsync("Reading table...", ReadAsync);
        Closed += (_, _) => _closed.Cancel();
    }

    private Grid RowView(BdtRow row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns) };
        string[] fields = [nameof(BdtRow.Address), nameof(BdtRow.Port), nameof(BdtRow.Mask)];
        for (var i = 0; i < fields.Length; i++)
        {
            var box = new TextBox { Margin = new Thickness(2), [!TextBox.TextProperty] = new ReflectionBinding(fields[i]) { Mode = BindingMode.TwoWay } };
            Grid.SetColumn(box, i);
            grid.Children.Add(box);
        }
        var remove = new Button { Content = "Remove", Margin = new Thickness(6, 2), VerticalAlignment = VerticalAlignment.Center };
        remove.Click += (_, _) => _editor.Rows.Remove(row);
        Grid.SetColumn(remove, fields.Length);
        grid.Children.Add(remove);
        return grid;
    }

    private async Task<string> ReadAsync()
    {
        await _editor.ReadAsync(_address.Text ?? "", _closed.Token);
        return _editor.Rows.Count switch { 0 => "The table is empty", 1 => "1 entry read", var n => $"{n} entries read" };
    }

    private async Task WriteAsync()
    {
        IReadOnlyList<BdtEntry> entries;
        try { entries = _editor.Check(); }
        catch (FormatException e) { _status.Text = e.Message; return; }

        var changes = _editor.Changes(entries);
        if (changes.Length == 0) { _status.Text = "There are no changes to write"; return; }
        if (!await new ConfirmBdtWindow(changes, _editor.Warning(entries)).ShowDialog<bool>(this)) return;

        await RunAsync("Writing table...", async () => await _editor.WriteAsync(entries, _closed.Token)
            ? "Table written, and confirmed by reading it back"
            : "The device accepted the table but now holds something different, shown above");
    }

    private async Task RunAsync(string busy, Func<Task<string>> action)
    {
        _status.Text = busy;
        _read.IsEnabled = _add.IsEnabled = _write.IsEnabled = _rows.IsEnabled = false;
        try { _status.Text = await action(); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { _status.Text = e.Message; }
        _read.IsEnabled = _rows.IsEnabled = true;
        _add.IsEnabled = _write.IsEnabled = _editor.CanWrite;
    }
}

public sealed class ConfirmBdtWindow : FormWindow
{
    public ConfirmBdtWindow(string changes, string? warning) : base("Write BBMD Table", 440)
    {
        Note("This replaces the table in the device:");
        Note(changes);
        Note("A wrong table can stop BACnet broadcasts between networks, or repeat them.");
        ShowMessage(warning);
        var write = new Button { Content = "Write" };
        write.Click += (_, _) => Close(true);
        Finish(write);
    }
}
