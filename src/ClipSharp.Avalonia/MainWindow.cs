using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using ClipSharp.Avalonia.Controls;
using ClipSharp.Avalonia.Views;

namespace ClipSharp.Avalonia;

public sealed class MainWindow : Window
{
    private readonly LinuxClipSharpHost _host = new();
    private readonly LookState _lookState = LookPalette.LoadState();
    private readonly HashSet<string> _selectedHighlights = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, Button> _navBtns = new();
    private readonly TextBlock _clipsCount = new() { Classes = { "meta" }, FontSize = 13, Margin = new Thickness(5, 0, 0, 0) };
    private readonly TextBlock _statusText = new() { Classes = { "meta" }, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _scanBtn = new() { Content = "Check for new matches", Classes = { "link" }, VerticalAlignment = VerticalAlignment.Center };
    private readonly ContentControl _stage = new();
    private readonly Border _queueBar = new();
    private readonly TextBlock _queueText = new() { FontWeight = global::Avalonia.Media.FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    private readonly HighlightsView _highlightsView;
    private readonly ClipsView _clipsView;
    private readonly StorageView _storageView;
    private readonly SettingsView _settingsView;

    private string _activeTab = "highlights";
    private string? _activeMap;

    public MainWindow()
    {
        Title = "ClipSharp";
        Width = 1260;
        Height = 780;
        MinWidth = 980;
        MinHeight = 620;
        SystemDecorations = SystemDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;

        this[!BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgPage");
        this[!ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Text");

        _highlightsView = new HighlightsView(
            _host,
            this,
            _selectedHighlights,
            SetStatus,
            map => { _activeMap = map; ApplyLook(); },
            UpdateQueueBar,
            ScanAsync);
        _clipsView = new ClipsView(_host, SetStatus);
        _storageView = new StorageView(_host, SetStatus);
        _settingsView = new SettingsView(_host, _lookState, ApplyLook, SetStatus);

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        root.Children.Add(BuildTitleBar());
        Grid.SetRow(_stage, 1);
        root.Children.Add(_stage);

        _queueBar = BuildQueueBar();
        Grid.SetRow(_queueBar, 2);
        root.Children.Add(_queueBar);
        Content = root;

        Closed += (_, _) => _host.Dispose();

        _host.LoadFromLedger();
        ApplyLook();
        SwitchTab("highlights");
        SetStatus(_host.Matches.Count == 0
            ? "Ready"
            : $"{_host.Matches.Count} {(_host.Matches.Count == 1 ? "match" : "matches")} loaded");
    }

    private Control BuildTitleBar()
    {
        var bar = new Border
        {
            [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgTop"),
            Height = 46,
            Padding = new Thickness(18, 0, 0, 0),
        };
        bar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is Border or Grid or StackPanel or TextBlock)
                BeginMoveDrag(e);
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto") };

        var brand = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0),
            Children = { UiIcons.BrandMark(22) },
        };
        row.Children.Add(brand);

        var tabs = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                MakeNavTab("highlights", "Highlights"),
                MakeNavTab("clips", "Clips", _clipsCount),
                MakeNavTab("storage", "Storage"),
                MakeNavTab("settings", "Settings"),
            }
        };
        Grid.SetColumn(tabs, 1);
        row.Children.Add(tabs);

        _scanBtn.Click += async (_, _) => await ScanAsync();
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Children = { _statusText, _scanBtn },
        };
        Grid.SetColumn(right, 3);
        row.Children.Add(right);

        var winBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var btnMin = new Button { Content = UiIcons.StrokeDynamic(UiIcons.WinMin, "Muted", 11, 1.2), Classes = { "win" } };
        btnMin.Click += (_, _) => WindowState = WindowState.Minimized;
        var btnMax = new Button { Content = UiIcons.StrokeDynamic(UiIcons.WinMax, "Muted", 10, 1.2), Classes = { "win" } };
        btnMax.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        var btnClose = new Button { Content = UiIcons.StrokeDynamic(UiIcons.WinClose, "Muted", 11, 1.2), Classes = { "win", "win-close" } };
        btnClose.Click += (_, _) => Close();
        winBtns.Children.Add(btnMin);
        winBtns.Children.Add(btnMax);
        winBtns.Children.Add(btnClose);
        Grid.SetColumn(winBtns, 4);
        row.Children.Add(winBtns);

        bar.Child = row;
        return bar;
    }

    private Button MakeNavTab(string id, string label, TextBlock? count = null)
    {
        Control content = count != null
            ? new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = label }, count } }
            : new TextBlock { Text = label };
        var btn = new Button { Content = content, Classes = { "nav" } };
        btn.Click += (_, _) => SwitchTab(id);
        _navBtns[id] = btn;
        return btn;
    }

    private Border BuildQueueBar()
    {
        var clearBtn = new Button { Content = "Clear", Classes = { "link" } };
        clearBtn.Click += (_, _) =>
        {
            _selectedHighlights.Clear();
            UpdateQueueBar();
            _highlightsView.Refresh();
        };
        var infoNote = new TextBlock
        {
            Text = "Automated CS2 video capture is Windows-only.",
            Classes = { "meta" },
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return new Border
        {
            [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgTop"),
            [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(20, 10),
            IsVisible = false,
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                Children =
                {
                    _queueText,
                    new Border { Child = infoNote, [Grid.ColumnProperty] = 1 },
                    new Border { Child = clearBtn, [Grid.ColumnProperty] = 2 },
                }
            }
        };
    }

    private void SwitchTab(string tab)
    {
        _activeTab = tab;
        foreach (var (id, btn) in _navBtns) btn.Classes.Set("active", id == tab);
        _clipsCount.Text = _host.Clips.Count > 0 ? _host.Clips.Count.ToString() : "";

        _stage.Content = tab switch
        {
            "clips" => _clipsView,
            "storage" => _storageView,
            "settings" => _settingsView,
            _ => _highlightsView,
        };

        if (tab == "highlights") _highlightsView.Refresh();
        else if (tab == "clips") _clipsView.Refresh();
        else if (tab == "storage") _storageView.Refresh();
        else if (tab == "settings") _settingsView.Refresh();
    }

    private async Task ScanAsync()
    {
        if (_host.IsScanning) return;
        _scanBtn.IsEnabled = false;
        try
        {
            await _host.ScanAsync(() => Dispatcher.UIThread.Post(() => SetStatus(_host.ScanMessage)));
            _clipsCount.Text = _host.Clips.Count > 0 ? _host.Clips.Count.ToString() : "";
            SetStatus(_host.ScanMessage);
            if (_activeTab == "highlights") _highlightsView.Refresh();
            else if (_activeTab == "storage") _storageView.Refresh();
        }
        catch (Exception ex)
        {
            SetStatus($"Scan failed: {ex.Message}");
        }
        finally
        {
            _scanBtn.IsEnabled = true;
        }
    }

    private void UpdateQueueBar()
    {
        var count = _selectedHighlights.Count;
        _queueBar.IsVisible = count > 0;
        _queueText.Text = $"{count} {(count == 1 ? "round" : "rounds")} in your list";
    }

    private void ApplyLook()
    {
        if (Application.Current != null)
            LookPalette.ApplyTo(Application.Current.Resources, _lookState.Look, _activeMap, _lookState.Custom);
    }

    private void SetStatus(string text)
    {
        _statusText.Text = text;
    }
}
