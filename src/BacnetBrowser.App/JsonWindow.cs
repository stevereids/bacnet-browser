using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BacnetBrowser.Core;

namespace BacnetBrowser.Desktop;

/// <summary>Shows an object's complex properties as JSON, checks edits while they are typed, and writes them back.</summary>
public sealed class JsonWindow : Window
{
    private readonly StructureEditor _editor;
    private readonly CancellationTokenSource _closed = new();
    private readonly TextBox _text = new()
    {
        AcceptsReturn = true,
        AcceptsTab = true,
        IsReadOnly = true,
        TextWrapping = TextWrapping.NoWrap,
        FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace"),
        FontSize = 13,
        VerticalContentAlignment = VerticalAlignment.Top,
    };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, MinHeight = 34 };
    private readonly TextBlock _skipped = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = Look.SmallFontSize, IsVisible = false };
    private readonly Button _read = new() { Content = "Read Again" };
    private readonly Button _revert = new() { Content = "Revert", IsEnabled = false };
    private readonly Button _write = new() { Content = "Write to Device", IsEnabled = false };
    private readonly DispatcherTimer _pause = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private IReadOnlyList<StructureChange> _changes = [];
    private string? _checked;
    private bool _busy, _discard;

    private bool Edited => !_busy && _text.Text != _editor.Text && _editor.Text.Length > 0;

    public JsonWindow(StructureEditor editor)
    {
        _editor = editor;
        Title = $"Edit as JSON  {editor.Title}";
        Width = 860;
        Height = 640;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        ToolTip.SetTip(_revert, "Throws away your edits and goes back to the values last read from the device");
        _read.Click += async (_, _) =>
        {
            if (!Edited || await ConfirmDiscardAsync()) await ReadAsync();
        };
        _revert.Click += (_, _) => { _text.Text = _editor.Text; Check(); };
        _write.Click += async (_, _) => await WriteAsync();
        _text.TextChanged += (_, _) =>
        {
            if (_busy || _text.Text == _checked) return; // raised late, so it may be about text already dealt with
            _write.IsEnabled = false; // until the new text has been checked
            _pause.Stop();
            _pause.Start();
        };
        _pause.Tick += (_, _) => Check();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 0, 0), Children = { _read, _revert, _write } };
        DockPanel.SetDock(buttons, Dock.Right);
        var bar = new DockPanel { Margin = new Thickness(0, 10, 0, 0), Children = { buttons, new StackPanel { Spacing = 4, Children = { _status, _skipped } } } };
        DockPanel.SetDock(bar, Dock.Bottom);
        Content = new DockPanel { Margin = new Thickness(12), Children = { bar, _text } };

        Opened += async (_, _) => await ReadAsync();
        Closing += async (_, e) =>
        {
            if (_discard || !Edited) return;
            e.Cancel = true;
            if (!await ConfirmDiscardAsync()) return;
            _discard = true;
            Close();
        };
        Closed += (_, _) => { _pause.Stop(); _closed.Cancel(); };
    }

    private Task<bool> ConfirmDiscardAsync() =>
        new ConfirmWindow("Unsaved Edits", "Your edits have not been written to the device. Discard them?", "Discard").ShowDialog<bool>(this);

    private void Check()
    {
        _pause.Stop();
        _checked = _text.Text;
        _changes = [];
        try
        {
            _changes = _editor.Check(_text.Text ?? "");
            Say(_changes.Count == 0 ? "No changes" : $"Format is correct. Changed: {string.Join(", ", _changes.Select(c => c.Name))}", null);
        }
        catch (StructureException e) { Say(e.Message, Brushes.IndianRed); }
        _write.IsEnabled = _changes.Count > 0;
        _revert.IsEnabled = Edited;
    }

    private void Say(string message, IBrush? colour)
    {
        _status.Text = message;
        if (colour is null) _status.ClearValue(TextBlock.ForegroundProperty);
        else _status.Foreground = colour;
    }

    private Task ReadAsync() => RunAsync("Reading...", async () =>
    {
        await _editor.ReadAsync(_closed.Token);
        _text.Text = _editor.Text;
        return "Read from the device. Edit the text, then write it back.";
    });

    private async Task WriteAsync()
    {
        Check(); // the text may have changed since the last check
        if (_changes.Count == 0) return;
        var changes = _changes;
        await RunAsync("Writing...", async () =>
        {
            var result = await _editor.WriteAsync(changes, _closed.Token);
            _text.Text = _editor.Text;
            return result;
        });
    }

    private async Task RunAsync(string busy, Func<Task<string>> action)
    {
        _busy = true;
        Say(busy, null);
        _text.IsReadOnly = true;
        _read.IsEnabled = _revert.IsEnabled = _write.IsEnabled = false;
        string message;
        IBrush? colour = null;
        try { message = await action(); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { (message, colour) = (e.Message, Brushes.IndianRed); }

        _skipped.Text = _editor.Skipped;
        _skipped.IsVisible = _editor.Skipped.Length > 0;
        _busy = false;
        _read.IsEnabled = true;
        _text.IsReadOnly = _editor.Text.Length == 0;
        if (_editor.Text.Length > 0) Check(); // sets the buttons to suit whatever text is left
        _pause.Stop();
        Say(message, colour);
    }
}

/// <summary>A yes or no question. Closes with true for yes.</summary>
public sealed class ConfirmWindow : FormWindow
{
    public ConfirmWindow(string title, string question, string yes) : base(title, 380)
    {
        Note(question);
        var button = new Button { Content = yes };
        button.Click += (_, _) => Close(true);
        Finish(button);
    }
}

/// <summary>What the person chose after a search found nothing.</summary>
public enum NoReplyChoice { Close, TryAgain, Settings }

/// <summary>Fault-finding steps for when a search finds nothing.</summary>
public sealed class NoReplyWindow : Window
{
    public NoReplyWindow(DiscoveryAdvice advice)
    {
        Title = advice.Heading;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var steps = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 12, 0) };
        for (var i = 0; i < advice.Steps.Count; i++)
        {
            var step = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*") };
            var text = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = advice.Steps[i].Title, FontWeight = FontWeight.SemiBold },
                    new SelectableTextBlock { Text = advice.Steps[i].Text, TextWrapping = TextWrapping.Wrap },
                },
            };
            Grid.SetColumn(text, 1);
            step.Children.Add(new TextBlock { Text = $"{i + 1}.", FontWeight = FontWeight.SemiBold });
            step.Children.Add(text);
            steps.Children.Add(step);
        }

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = advice.Heading, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = advice.Summary, TextWrapping = TextWrapping.Wrap },
                new ScrollViewer { MaxHeight = 440, Content = steps },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { Choice("Open Settings", NoReplyChoice.Settings), Choice("Try Again", NoReplyChoice.TryAgain, isDefault: true), Choice("Close", NoReplyChoice.Close, isCancel: true) },
                },
            },
        };
    }

    private Button Choice(string text, NoReplyChoice choice, bool isDefault = false, bool isCancel = false)
    {
        var button = new Button { Content = text, IsDefault = isDefault, IsCancel = isCancel };
        button.Click += (_, _) => Close(choice);
        return button;
    }
}
