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
    private readonly MainViewModel _vm;
    private readonly string _namesPath;
    private bool _advising;
    private readonly TreeView _tree;
    private readonly WindowLayout _layout = WindowLayout.Load();
    private readonly Grid _body;

    public MainWindow(string? propertyNamesPath = null)
    {
        _namesPath = propertyNamesPath ?? PropertyNames.DefaultPath;
        var names = propertyNamesPath is null ? PropertyNames.LoadDefault() : PropertyNames.Load(propertyNamesPath);
        _vm = new MainViewModel(BrowserSettings.Load(), names, action => Dispatcher.UIThread.Post(action));

        Title = "BACnet Browser";
        MinWidth = 600;
        MinHeight = 360;
        DataContext = _vm;

        _tree = BuildTree();
        _body = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(_layout.TreeWidth, GridUnitType.Pixel) { MinWidth = 150 },
                new ColumnDefinition(5, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 250 },
            },
        };
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns };
        var properties = BuildProperties();
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(properties, 2);
        var hint = new TextBlock
        {
            Text = "No devices yet.\nPress Ctrl+W, or right-click here, to send a Who-Is.",
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Opacity = 0.6,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20),
            IsHitTestVisible = false,
            IsVisible = _vm.Networks.Count == 0,
        };
        _vm.Networks.CollectionChanged += (_, _) => hint.IsVisible = _vm.Networks.Count == 0;
        _body.Children.AddRange([_tree, hint, splitter, properties]);

        var menu = BuildMenu();
        var status = BuildStatusBar();
        DockPanel.SetDock(menu, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        Content = new DockPanel { Children = { menu, status, _body } };
        RestoreLayout();

        Opened += async (_, _) =>
        {
            // Nothing touches the network until the disclaimer has been agreed to.
            if (!Disclaimer.IsAccepted())
            {
                if (!await new DisclaimerWindow().ShowDialog<bool>(this)) { Close(); return; }
                Disclaimer.Accept();
            }
            // First run: let the user choose the adapter before anything is sent.
            if (_vm.Settings is { SecureConnect: false, Interface.Length: 0 }) await ShowSettingsAsync();
            else _vm.Connect();
        };
        _vm.NothingFound += ShowAdvice;
        Closing += (_, _) => SaveLayout();
        Closed += (_, _) => _vm.Dispose();
    }

    private void RestoreLayout()
    {
        Width = _layout.Width;
        Height = _layout.Height;
        // The screen it was last on may have been unplugged, so only go back if the title bar would show.
        if (_layout.X is { } x && _layout.Y is { } y && Screens.All.Any(s => s.WorkingArea.Contains(new PixelPoint(x + 100, y + 10))))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
        }
        if (_layout.Maximised) WindowState = WindowState.Maximized;
    }

    private void SaveLayout()
    {
        _layout.Maximised = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            // While maximised or minimised, the last normal size is worth keeping instead.
            (_layout.X, _layout.Y) = (Position.X, Position.Y);
            (_layout.Width, _layout.Height) = (ClientSize.Width, ClientSize.Height);
        }
        _layout.TreeWidth = _body.ColumnDefinitions[0].ActualWidth;
        _layout.Save();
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
        tree.Styles.AddRange(Look.StatusStyles());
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
            e.Handled = true;
            if (e.Source is not StyledElement { DataContext: TreeNode { Kind: not NodeKind.Network } node })
            {
                // A network, or the empty space around the items.
                new ContextMenu { Items = { Item("Send Who-Is", () => _vm.DiscoverAsync()) } }.Open(tree);
                return;
            }
            tree.SelectedItem = node;
            NodeMenu(node).Open(tree);
        };
        return tree;
    }

    private ContextMenu NodeMenu(TreeNode node)
    {
        var menu = new ContextMenu();
        menu.Items.Add(Item(node.Kind == NodeKind.Device ? "Read objects again" : "Read properties", () => _vm.OpenAsync(node, reload: true)));
        if (MainViewModel.HasStructure(node))
            menu.Items.Add(Item("Edit as JSON...", () => { ShowJson(_vm.CreateStructureEditor(node)); return Task.CompletedTask; }));
        if (MainViewModel.IsTrendLog(node))
            menu.Items.Add(Item("Upload trend log...", () => { ShowTrendLog(node); return Task.CompletedTask; }));
        if (node.ObjectId.type == BacnetObjectTypes.OBJECT_DEVICE)
        {
            menu.Items.Add(Item("Open web page", () => OpenWebPageAsync(node)));
            menu.Items.Add(Item("Synchronise time...", () => SynchroniseTimeAsync(node)));
            if (!_vm.Settings.SecureConnect) // it is read straight over BACnet/IP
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
                    MinWidth = 28,
                    Padding = new Thickness(4, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = node.Badge,
                        Foreground = Brushes.White,
                        FontSize = Look.BadgeFontSize,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                },
                new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    [!TextBlock.TextProperty] = new ReflectionBinding(nameof(TreeNode.Title)),
                    [!Control.TagProperty] = new ReflectionBinding(nameof(TreeNode.Status)),
                },
            },
        };
    }

    private DockPanel BuildProperties()
    {
        var heading = new TextBlock
        {
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(10, 6),
            MinHeight = 16,
            [!TextBlock.TextProperty] = new ReflectionBinding(nameof(MainViewModel.Header)),
        };
        var list = Look.Table(
            Look.Column<PropertyRow>("ID", new GridLength(60), r => r.Id.ToString()),
            Look.Column<PropertyRow>("Property", new GridLength(200), r => r.Name),
            Look.Column<PropertyRow>("Value", new GridLength(1, GridUnitType.Star), r => r.Value, wrap: true, faint: r => r.IsError));
        list.Bind(ItemsControl.ItemsSourceProperty, new ReflectionBinding(nameof(MainViewModel.Properties)));
        list.Bind(ListBox.SelectedItemProperty, new ReflectionBinding(nameof(MainViewModel.SelectedRow)) { Mode = BindingMode.TwoWay });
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
        // The transparent background lets the space around the heading take clicks too.
        var panel = new DockPanel { Background = Brushes.Transparent, Children = { heading, list } };
        panel.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            var refresh = Item("Refresh values", _vm.RefreshPropertiesAsync);
            refresh.IsEnabled = _vm.CanRefreshProperties;
            var menu = new ContextMenu { Items = { refresh } };
            if (e.Source is StyledElement { DataContext: PropertyRow row })
            {
                list.SelectedItem = row;
                menu.Items.Add(Item("Write property...", () => WriteAsync(row)));
                if (_vm.IsComplex(row)) menu.Items.Add(Item("Edit as JSON...", () => { ShowJson(_vm.CreateStructureEditor(row)); return Task.CompletedTask; }));
            }
            menu.Open(panel);
        };
        return panel;
    }

    private static Border BuildStatusBar()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,*,2*"), ColumnSpacing = 12 };
        string[] sources = [nameof(MainViewModel.Connection), nameof(MainViewModel.Selection), nameof(MainViewModel.Status)];
        for (var i = 0; i < sources.Length; i++)
        {
            var text = new TextBlock
            {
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
            Padding = new Thickness(10, 4),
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

    private void ShowJson(StructureEditor? editor)
    {
        if (editor is not null) new JsonWindow(editor).Show(this);
    }

    private async Task OpenWebPageAsync(TreeNode node)
    {
        if (await _vm.FindWebPageAsync(node) is { } page && !await Launcher.LaunchUriAsync(page))
            _vm.Notify($"The web browser could not be started. The page is {page}");
    }

    private async void ShowAdvice(DiscoveryAdvice advice, uint? instance)
    {
        // Nothing to show it on, or the person has already moved on to a dialog such as Settings.
        if (_advising || !IsVisible || OwnedWindows.OfType<FormWindow>().Any()) return;
        _advising = true;
        var choice = await new NoReplyWindow(advice).ShowDialog<NoReplyChoice>(this);
        _advising = false;
        if (choice == NoReplyChoice.Settings) await ShowSettingsAsync();
        else if (choice == NoReplyChoice.TryAgain) await _vm.DiscoverAsync(instance);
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
