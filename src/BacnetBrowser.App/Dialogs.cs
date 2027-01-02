using System.Globalization;
using System.IO.BACnet;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BacnetBrowser.Core;

namespace BacnetBrowser.Desktop;

/// <summary>A small fixed-size window of labelled fields with a message line and buttons.</summary>
public abstract class FormWindow : Window
{
    private readonly StackPanel _fields = new() { Spacing = 8 };
    private StackPanel? _section;
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed, IsVisible = false };

    protected FormWindow(string title, double width)
    {
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
    }

    protected T Field<T>(string label, T control) where T : Control
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*") };
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetColumn(control, 1);
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(control);
        Add(row);
        return control;
    }

    /// <summary>Starts a group that the fields after it belong to, so that they can be shown or hidden together.</summary>
    protected StackPanel Section()
    {
        _section = new StackPanel { Spacing = _fields.Spacing };
        _fields.Children.Add(_section);
        return _section;
    }

    private void Add(Control control) => (_section ?? _fields).Children.Add(control);

    protected void Note(string text) =>
        Add(new TextBlock { Text = text, Opacity = 0.7, FontSize = Look.SmallFontSize, TextWrapping = TextWrapping.Wrap });

    protected void Finish(Button action, bool canCancel = true)
    {
        action.IsDefault = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true, IsVisible = canCancel };
        cancel.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 12,
            Children =
            {
                _fields,
                _message,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { action, cancel },
                },
            },
        };
    }

    protected void ShowMessage(string? text)
    {
        _message.Text = text;
        _message.IsVisible = !string.IsNullOrEmpty(text);
    }

    /// <summary>Text as a whole number, or -1 (which every caller rejects) if it is not one.</summary>
    protected static int Number(TextBox box) =>
        int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
}

/// <summary>Closes with true only if the person selects I Agree.</summary>
public sealed class DisclaimerWindow : Window
{
    public DisclaimerWindow()
    {
        Title = "BACnet Browser";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var text = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 12, 0) };
        foreach (var (heading, body) in Disclaimer.Sections)
        {
            text.Children.Add(new TextBlock { Text = heading, FontWeight = FontWeight.SemiBold, FontSize = 14 });
            text.Children.Add(new SelectableTextBlock { Text = body, FontSize = 13, LineHeight = 19, TextWrapping = TextWrapping.Wrap });
        }

        // Neither button is the default, so a stray Enter cannot agree by accident.
        var agree = new Button { Content = "I Agree" };
        agree.Click += (_, _) => Close(true);
        var decline = new Button { Content = "Decline and Exit", IsCancel = true };
        decline.Click += (_, _) => Close(false);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = "Please read the following before using BACnet Browser.", TextWrapping = TextWrapping.Wrap },
                new ScrollViewer { MaxHeight = 460, Content = text },
                new TextBlock { Text = "Select I Agree to accept these terms and continue. You will only be asked once.", TextWrapping = TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { agree, decline },
                },
            },
        };
    }
}

public sealed class SettingsWindow : FormWindow
{
    public SettingsWindow(BrowserSettings current) : base("Settings", 480)
    {
        var kind = Field("Connection", new ComboBox { ItemsSource = new[] { "BACnet/IP", "BACnet/SC" }, SelectedIndex = current.SecureConnect ? 1 : 0 });

        var ip = Section();
        var addresses = BrowserSettings.LocalAddresses();
        var adapter = Field("Interface", new ComboBox { ItemsSource = addresses });
        adapter.SelectedIndex = Math.Max(0, addresses.ToList().IndexOf(current.Interface));
        var port = Field("Port", Box(current.Port));
        ToolTip.SetTip(port, "UDP port for broadcast, unicast and listening. Use 0 (any free port) with a foreign device.");
        Note("To connect as a foreign device, enter the BBMD address and set Port to 0. Leave the address empty for normal broadcasts.");
        var foreign = Field("Foreign device", new TextBox { Text = current.ForeignDevice, PlaceholderText = "BBMD address" });
        var bbmdPort = Field("BBMD port", Box(current.BbmdPort));
        var ttl = Field("TTL (s)", Box(current.Ttl));

        var sc = Section();
        var hub = Field("Primary hub", new TextBox { Text = current.ScHub, PlaceholderText = "wss://hub.example:4443" });
        var failover = Field("Failover hub", new TextBox { Text = current.ScFailoverHub, PlaceholderText = "Optional" });
        Note("The certificates come from whoever runs the site's BACnet/SC network. A .pfx or .p12 file includes the private key. Other types need it in a separate file.");
        var certificate = FileField("Certificate", current.ScCertificate, "This program's certificate", "*.pfx", "*.p12", "*.pem", "*.crt", "*.cer");
        var key = FileField("Private key", current.ScPrivateKey, "Not needed for .pfx or .p12", "*.key", "*.pem");
        var password = Field("Password", new TextBox { Text = current.ScPassword, PasswordChar = '\u2022', PlaceholderText = "If the file has one" });
        ToolTip.SetTip(password, OperatingSystem.IsWindows() ? "Saved encrypted, for your Windows account on this PC only." : "Not saved on this system, so it has to be entered again each time.");
        var authority = FileField("CA certificate", current.ScAuthority, "Issuer of the hub's certificate", "*.pem", "*.crt", "*.cer");

        Section();
        var timeout = Field("APDU timeout (ms)", Box(current.ApduTimeout));
        var property = Field("Default property", Box(current.DefaultProperty));
        ToolTip.SetTip(property, "Property shown beside each tree item. 77 is the object name.");
        var details = Field("Add tree details", new CheckBox { IsChecked = current.AddTreeDetails });
        ToolTip.SetTip(details, "Shows the default property beside every object in the tree.");
        var colours = Field("Colourise status", new CheckBox { IsChecked = current.ColouriseStatus });
        ToolTip.SetTip(colours, "Tree text: blue for fault, orange for overridden or commanded at priority 8, red for in alarm, magenta for out of service. If several apply, the first of these is shown.");

        void ShowSections() => (ip.IsVisible, sc.IsVisible) = (kind.SelectedIndex == 0, kind.SelectedIndex == 1);
        kind.SelectionChanged += (_, _) => { ShowSections(); ShowMessage(null); };
        ShowSections();

        var save = new Button { Content = "Save" };
        save.Click += (_, _) =>
        {
            var settings = current.Clone();
            settings.SecureConnect = kind.SelectedIndex == 1;
            settings.ApduTimeout = Number(timeout);
            settings.DefaultProperty = Number(property);
            settings.AddTreeDetails = details.IsChecked == true;
            settings.ColouriseStatus = colours.IsChecked == true;
            if (adapter.SelectedItem is string address) settings.Interface = address;
            else if (!settings.SecureConnect) { ShowMessage("No network adapter was found."); return; }
            // The hidden half keeps what it had, so switching back and forth loses nothing.
            if (settings.SecureConnect)
            {
                settings.ScHub = HubAddress(hub);
                settings.ScFailoverHub = HubAddress(failover);
                settings.ScCertificate = Trimmed(certificate);
                settings.ScPrivateKey = Trimmed(key);
                settings.ScPassword = password.Text ?? "";
                settings.ScAuthority = Trimmed(authority);
            }
            else
            {
                settings.Port = Number(port);
                settings.ForeignDevice = Trimmed(foreign);
                settings.BbmdPort = Number(bbmdPort);
                settings.Ttl = Number(ttl);
            }
            if ((settings.Validate() ?? settings.CheckCertificates()) is { } problem) { ShowMessage(problem); return; }
            try { settings.Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ShowMessage($"The settings could not be saved. {e.Message}"); return; }
            Close(settings);
        };
        Finish(save);
    }

    private static string Trimmed(TextBox box) => box.Text?.Trim() ?? "";

    private static string HubAddress(TextBox box) =>
        Trimmed(box) is { Length: > 0 } text && !text.Contains("://", StringComparison.Ordinal) ? "wss://" + text : Trimmed(box);

    private static TextBox Box(int value) => new() { Text = value.ToString(CultureInfo.InvariantCulture) };

    private TextBox FileField(string label, string path, string hint, params string[] patterns)
    {
        var box = new TextBox { Text = path, PlaceholderText = hint };
        var browse = new Button { Content = "Browse...", Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = label,
                FileTypeFilter = [new FilePickerFileType(label) { Patterns = patterns }, FilePickerFileTypes.All],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } chosen) box.Text = chosen;
        };
        DockPanel.SetDock(browse, Dock.Right);
        Field(label, new DockPanel { Children = { browse, box } });
        return box;
    }
}

public sealed class FindDeviceWindow : FormWindow
{
    public FindDeviceWindow() : base("Find Device", 340)
    {
        var instance = Field("Device instance", new TextBox());
        var find = new Button { Content = "Find" };
        find.Click += (_, _) =>
        {
            var n = Number(instance);
            if (n is < 0 or > 4194303) ShowMessage("Enter a device instance from 0 to 4194303.");
            else Close((uint)n);
        };
        Finish(find);
        Opened += (_, _) => instance.Focus();
    }
}

/// <summary>Closes with true for UTC, false for local time, or null if cancelled.</summary>
public sealed class TimeSyncWindow : FormWindow
{
    public TimeSyncWindow(uint device) : base("Synchronise Time", 400)
    {
        Note($"Sets the clock of device {device} from this computer's clock.");
        var kind = Field("Send as", new ComboBox { ItemsSource = new[] { "Local time", "UTC" }, SelectedIndex = 0 });
        var clock = Field("Time to send", new TextBlock { VerticalAlignment = VerticalAlignment.Center });
        void Tick() => clock.Text = (kind.SelectedIndex == 1 ? DateTime.UtcNow : DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => Tick());
        kind.SelectionChanged += (_, _) => Tick();
        Tick();
        timer.Start();
        Closed += (_, _) => timer.Stop();
        Note("With UTC, the device works out local time from its own UTC offset.");

        var send = new Button { Content = "Send" };
        send.Click += (_, _) => Close((bool?)(kind.SelectedIndex == 1));
        Finish(send);
    }
}

public sealed class WriteWindow : FormWindow
{
    public WriteWindow(WriteTarget target) : base($"BACnet WriteProperty  {target.Title}", 500)
    {
        Field("Property", new TextBox { Text = $"{target.Row.Name} ({target.Row.Id})", IsReadOnly = true });
        var index = Field("Array index", new TextBox { PlaceholderText = "Whole property" });
        var value = Field("Value", new TextBox { Text = target.SuggestedText });
        var tags = ValueText.WritableTags;
        var tag = Field("Data type", new ComboBox { ItemsSource = tags.Select(ValueText.TagName).ToList() });
        tag.SelectedIndex = tags.ToList().IndexOf(target.SuggestedTag);
        var priority = Field("Priority", new ComboBox
        {
            ItemsSource = new[] { "None" }.Concat(Enumerable.Range(1, 16).Select(p => $"Priority {p}")).ToList(),
        });
        priority.SelectedIndex = target.DefaultPriority ?? 0;
        Note("To release a priority, write data type Null at that priority.");
        tag.SelectionChanged += (_, _) => value.IsEnabled = tags[tag.SelectedIndex] != BacnetApplicationTags.BACNET_APPLICATION_TAG_NULL;

        var write = new Button { Content = "Write" };
        write.Click += async (_, _) =>
        {
            uint? arrayIndex = null;
            if (!string.IsNullOrWhiteSpace(index.Text))
            {
                if (Number(index) < 0) { ShowMessage("Array index must be a whole number, or empty."); return; }
                arrayIndex = (uint)Number(index);
            }
            ShowMessage(null);
            write.IsEnabled = false;
            try
            {
                await target.WriteAsync(tags[tag.SelectedIndex], value.Text ?? "",
                    priority.SelectedIndex > 0 ? (byte)priority.SelectedIndex : null, arrayIndex);
                Close(true);
            }
            catch (Exception e) { ShowMessage(e.Message); }
            finally { write.IsEnabled = true; }
        };
        Finish(write);
        Opened += (_, _) => { value.Focus(); value.SelectAll(); };
    }
}

public sealed class AboutWindow : FormWindow
{
    public AboutWindow() : base("About BACnet Browser", 380)
    {
        Note($"BACnet Browser {typeof(AboutWindow).Assembly.GetName().Version?.ToString(3)}\nSteve Reid");
        Note("Built with Avalonia (MIT licence) and the ela-compil BACnet library (MIT licence).");
        var ok = new Button { Content = "OK" };
        ok.IsCancel = true; // Escape closes it too
        ok.Click += (_, _) => Close();
        Finish(ok, canCancel: false);
    }
}
