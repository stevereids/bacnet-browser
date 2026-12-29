using System.IO.BACnet;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using BacnetBrowser.Core;

namespace BacnetBrowser.Desktop;

/// <summary>Tree on the left, properties on the right, status along the bottom.</summary>
public sealed class MainWindow : Window
{
    private const string PropertyColumns = "60,190,*";

    private readonly MainViewModel _vm;
    private readonly string _namesPath;
    private readonly TreeView _tree;

    public MainWindow(string? propertyNamesPath = null)
    {
        _namesPath = propertyNamesPath ?? PropertyNames.DefaultPath;
        var names = propertyNamesPath is null ? PropertyNames.LoadDefault() : PropertyNames.Load(propertyNamesPath);
        _vm = new MainViewModel(BrowserSettings.Load(), names, action => Dispatcher.UIThread.Post(action));

        Title = "BACnet Browser";
        Width = 1100;
        Height = 680;
        MinWidth = 600;
        MinHeight = 360;
        DataContext = _vm;

        _tree = BuildTree();
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("330,5,*") };
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns };
        var properties = BuildProperties();
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(properties, 2);
        body.Children.AddRange([_tree, splitter, properties]);

        var menu = BuildMenu();
        var status = BuildStatusBar();
        DockPanel.SetDock(menu, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        Content = new DockPanel { Children = { menu, status, body } };

        Opened += async (_, _) =>
        {
            // First run: let the user choose the adapter before anything is sent.
            if (_vm.Settings.Interface.Length == 0) await ShowSettingsAsync();
            else _vm.Connect();
        };
        Closed += (_, _) => _vm.Dispose();
    }

    private Menu BuildMenu() => new()
    {
        Items =
        {
            new MenuItem
            {
                Header = "_File",
                Items =
                {
                    Item("_Settings...", ShowSettingsAsync),
                    Item("Open _Property Names File", OpenNamesFileAsync),
                    Item("Send '_Who-Is'", () => _vm.DiscoverAsync(), new KeyGesture(Key.W, KeyModifiers.Control)),
                    Item("_Find Device...", FindDeviceAsync, new KeyGesture(Key.F, KeyModifiers.Control)),
                    Item("_Refresh Properties", _vm.RefreshPropertiesAsync, new KeyGesture(Key.F5)),
                    new Separator(),
                    Item("_Export EDE...", () => ExportEdeAsync(null)),
                    new Separator(),
                    Item("E_xit", () => { Close(); return Task.CompletedTask; }),
                },
            },
            new MenuItem { Header = "_Help", Items = { Item("_About", () => new AboutWindow().ShowDialog(this)) } },
        },
    };

    private MenuItem Item(string header, Func<Task> action, KeyGesture? key = null)
    {
        var item = new MenuItem { Header = header, InputGesture = key };
        item.Click += async (_, _) => await action();
        if (key is not null)
            // InputGesture only shows the shortcut, so the key itself is handled here.
            KeyDown += async (_, e) =>
            {
                if (!key.Matches(e)) return;
                e.Handled = true;
                await action();
            };
        return item;
    }

    private TreeView BuildTree()
    {
        var tree = new TreeView
        {
            ItemTemplate = new FuncTreeDataTemplate<TreeNode>((node, _) => NodeView(node), node => node.Children),
            [!ItemsControl.ItemsSourceProperty] = new ReflectionBinding(nameof(MainViewModel.Networks)),
        };
        tree.Styles.Add(new Style(x => x.OfType<TreeViewItem>())
        {
            Setters =
            {
                new Setter(TreeViewItem.IsExpandedProperty, new ReflectionBinding(nameof(TreeNode.IsExpanded)) { Mode = BindingMode.TwoWay }),
            },
        });
        tree.DoubleTapped += async (_, e) =>
        {
            if (e.Source is StyledElement { DataContext: TreeNode node }) await _vm.OpenAsync(node);
        };
        tree.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || tree.SelectedItem is not TreeNode node) return;
            e.Handled = true;
            await _vm.OpenAsync(node);
        };

        tree.ContextRequested += (_, e) =>
        {
            if (e.Source is not StyledElement { DataContext: TreeNode { Kind: not NodeKind.Network } node }) return;
            e.Handled = true;
            tree.SelectedItem = node;
            NodeMenu(node).Open(tree);
        };
        return tree;
    }

    private ContextMenu NodeMenu(TreeNode node)
    {
        var menu = new ContextMenu();
        menu.Items.Add(Item(node.Kind == NodeKind.Device ? "Read objects again" : "Read properties", () => _vm.OpenAsync(node, reload: true)));
        if (MainViewModel.IsTrendLog(node))
            menu.Items.Add(Item("Upload trend log...", () => { ShowTrendLog(node); return Task.CompletedTask; }));
        if (node.ObjectId.type == BacnetObjectTypes.OBJECT_DEVICE)
        {
            menu.Items.Add(Item("Synchronise time...", () => SynchroniseTimeAsync(node)));
            menu.Items.Add(Item("BBMD table (BDT)...", () => { ShowBdt(node); return Task.CompletedTask; }));
            menu.Items.Add(Item("Export EDE...", () => ExportEdeAsync(node)));
        }
        return menu;
    }

    private static Control NodeView(TreeNode node)
    {
        var colour = node.Kind switch
        {
            NodeKind.Network => Brushes.SlateGray,
            NodeKind.Device => Brushes.SteelBlue,
            _ => Brushes.SeaGreen,
        };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new Border
                {
                    Background = colour,
                    CornerRadius = new CornerRadius(3),
                    MinWidth = 30,
                    Padding = new Thickness(4, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = node.Badge,
                        Foreground = Brushes.White,
                        FontSize = 10,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                },
                new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    [!TextBlock.TextProperty] = new ReflectionBinding(nameof(TreeNode.Title)),
                },
            },
        };
    }

    private DockPanel BuildProperties()
    {
        var heading = new TextBlock
        {
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(12, 8),
            MinHeight = 20,
            [!TextBlock.TextProperty] = new ReflectionBinding(nameof(MainViewModel.Header)),
        };
        var columns = Row(new TextBlock { Text = "ID" }, new TextBlock { Text = "Property" }, new TextBlock { Text = "Value" });
        columns.Margin = new Thickness(12, 4);
        columns.Opacity = 0.7;

        var list = new ListBox
        {
            ItemTemplate = new FuncDataTemplate<PropertyRow>((row, _) => row is null ? new Panel() : Row(
                new TextBlock { Text = row.Id.ToString() },
                new TextBlock { Text = row.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = row.Value, TextWrapping = TextWrapping.Wrap, Opacity = row.IsError ? 0.6 : 1 })),
            [!ItemsControl.ItemsSourceProperty] = new ReflectionBinding(nameof(MainViewModel.Properties)),
            [!ListBox.SelectedItemProperty] = new ReflectionBinding(nameof(MainViewModel.SelectedRow)) { Mode = BindingMode.TwoWay },
        };
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 4)),
            },
        });
        list.DoubleTapped += async (_, e) =>
        {
            if (e.Source is StyledElement { DataContext: PropertyRow row }) await WriteAsync(row);
        };
        list.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || list.SelectedItem is not PropertyRow row) return;
            e.Handled = true;
            await WriteAsync(row);
        };

        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(columns, Dock.Top);
        return new DockPanel { Children = { heading, columns, list } };
    }

    private static Grid Row(params Control[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(PropertyColumns) };
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    private static Border BuildStatusBar()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,*,2*"), ColumnSpacing = 12 };
        string[] sources = [nameof(MainViewModel.Connection), nameof(MainViewModel.Selection), nameof(MainViewModel.Status)];
        for (var i = 0; i < sources.Length; i++)
        {
            var text = new TextBlock
            {
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                [!TextBlock.TextProperty] = new ReflectionBinding(sources[i]),
                [!ToolTip.TipProperty] = new ReflectionBinding(sources[i]),
            };
            Grid.SetColumn(text, i);
            grid.Children.Add(text);
        }
        return new Border
        {
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 5),
            Child = grid,
        };
    }

    private async Task ShowSettingsAsync()
    {
        if (await new SettingsWindow(_vm.Settings).ShowDialog<BrowserSettings?>(this) is { } settings)
            _vm.ApplySettings(settings);
    }

    private async Task OpenNamesFileAsync()
    {
        var opened = File.Exists(_namesPath) && await Launcher.LaunchFileInfoAsync(new FileInfo(_namesPath));
        _vm.Notify(opened ? "Restart BACnet Browser to use changes to the property names" : $"Could not open {_namesPath}");
    }

    private async Task FindDeviceAsync()
    {
        if (await new FindDeviceWindow().ShowDialog<uint?>(this) is { } instance)
            await _vm.DiscoverAsync(instance);
    }

    private void ShowTrendLog(TreeNode node)
    {
        if (_vm.CreateTrendLogReader(node) is { } read) new TrendLogWindow(node.Title, read).Show(this);
    }

    private void ShowBdt(TreeNode node)
    {
        if (_vm.CreateBbmdClient() is not { } client) return;
        var (address, note) = node.Device!.BbmdAddress;
        new BdtWindow($"Device {node.Device.Instance}", address, note, client).Show(this);
    }

    private async Task SynchroniseTimeAsync(TreeNode node)
    {
        if (await new TimeSyncWindow(node.Device!.Instance).ShowDialog<bool?>(this) is { } utc)
            await _vm.SynchroniseTimeAsync(node, utc);
    }

    private async Task ExportEdeAsync(TreeNode? node)
    {
        var devices = _vm.DevicesToExport(node);
        if (devices.Count == 0) { _vm.Notify("There are no devices to export. Send Who-Is first."); return; }
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = devices.Count == 1 ? $"Export EDE for device {devices[0].Instance}" : $"Export EDE for {devices.Count} devices",
            SuggestedFileName = devices.Count == 1 ? $"Device{devices[0].Instance}_ede.csv" : "site_ede.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [TrendLogWindow.CsvFiles],
        });
        if (file?.TryGetLocalPath() is { } path) await _vm.ExportEdeAsync(devices, path);
    }

    private async Task WriteAsync(PropertyRow row)
    {
        if (_vm.CreateWriteTarget(row) is not { } target) return;
        if (await new WriteWindow(target).ShowDialog<bool>(this))
            await _vm.RefreshPropertiesAsync();
    }
}
