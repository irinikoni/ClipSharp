using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ClipSharp.Core.Win32;

namespace ClipSharp.Avalonia.Views;

/// <summary>
/// Port of ClipSharp's Settings page: live Appearance look picker (Library, Green, colourways,
/// custom colours), auto-saved Scanning/Highlights and Sharing settings, and Linux environment info.
/// </summary>
public sealed class SettingsView : Grid
{
    private readonly LinuxClipSharpHost _host;
    private readonly Action<string> _onStatus;
    private readonly LookState _lookState;
    private readonly Action _onLookChanged;
    private readonly ContentControl _paneHost = new();
    private readonly Dictionary<string, Button> _navBtns = new();
    private string _section = "appearance";

    public SettingsView(LinuxClipSharpHost host, LookState lookState, Action onLookChanged, Action<string> onStatus)
    {
        _host = host;
        _lookState = lookState;
        _onLookChanged = onLookChanged;
        _onStatus = onStatus;

        ColumnDefinitions = new ColumnDefinitions("210,*");
        var nav = new StackPanel
        {
            Margin = new Thickness(12, 22, 12, 12),
            Spacing = 2,
            Children =
            {
                MakeNav("appearance", "Appearance"),
                MakeNav("highlights", "Highlights"),
                MakeNav("sharing", "Sharing"),
                MakeNav("environment", "Environment"),
            }
        };
        Children.Add(new Border
        {
            [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgTop"),
            [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = nav,
        });

        var scroller = new ScrollViewer { Content = _paneHost };
        SetColumn(scroller, 1);
        Children.Add(scroller);
    }

    public void Refresh()
    {
        foreach (var (id, btn) in _navBtns) btn.Classes.Set("active", id == _section);
        _paneHost.Content = _section switch
        {
            "highlights" => BuildHighlightsPane(),
            "sharing" => BuildSharingPane(),
            "environment" => BuildEnvironmentPane(),
            _ => BuildAppearancePane(),
        };
    }

    private Button MakeNav(string id, string label)
    {
        var btn = new Button { Content = label, Classes = { "side-btn" } };
        btn.Click += (_, _) => { _section = id; Refresh(); };
        _navBtns[id] = btn;
        return btn;
    }

    private Control BuildAppearancePane()
    {
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 16, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        page.Children.Add(new TextBlock { Text = "Appearance", Classes = { "h1" } });
        page.Children.Add(new TextBlock { Text = "Pick how ClipSharp looks. Changes save right away.", Classes = { "meta" } });

        var grid = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var look in LookPalette.Looks)
        {
            var isCurrent = _lookState.Look == look.Id;
            var bgHex = look.Id == "custom" ? (_lookState.Custom?.Bg ?? look.Bg) : look.Bg;
            var accHex = look.Id == "custom" ? (_lookState.Custom?.Accent ?? look.Accent) : look.Accent;

            var swatch = new Border
            {
                Width = 176,
                Height = 40,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.Parse(bgHex)),
                Child = new Border
                {
                    Width = 54,
                    Height = 8,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(10, 0, 0, 8),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Background = new SolidColorBrush(Color.Parse(accHex)),
                }
            };

            var tile = new Button
            {
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(10),
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(isCurrent ? 2 : 1),
                [!Button.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(isCurrent ? "Accent" : "Line"),
                [!Button.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(isCurrent ? "BgHover" : "BgRow"),
                Cursor = new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.Hand),
                Content = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        swatch,
                        new TextBlock { Text = look.Name, FontWeight = FontWeight.SemiBold, FontSize = 13.5 },
                        new TextBlock { Text = look.Text, Classes = { "meta" }, FontSize = 11.5, Width = 176, TextWrapping = TextWrapping.Wrap },
                    }
                }
            };
            tile.Click += (_, _) =>
            {
                _lookState.Look = look.Id;
                if (look.Id == "custom" && _lookState.Custom == null)
                    _lookState.Custom = new CustomLook();
                LookPalette.SaveState(_lookState);
                _onLookChanged();
                Refresh();
            };
            grid.Children.Add(tile);
        }
        page.Children.Add(grid);

        if (_lookState.Look == "custom")
        {
            var custom = _lookState.Custom ?? new CustomLook();
            var bgBox = new TextBox { Text = custom.Bg, Width = 120 };
            var accBox = new TextBox { Text = custom.Accent, Width = 120 };
            var applyBtn = new Button { Content = "Apply colours", Classes = { "btn", "btn-sm" } };
            applyBtn.Click += (_, _) =>
            {
                _lookState.Custom = new CustomLook(bgBox.Text?.Trim() ?? "#33291F", accBox.Text?.Trim() ?? "#DFC08C", custom.Classic);
                LookPalette.SaveState(_lookState);
                _onLookChanged();
                _onStatus("Updated custom colours.");
                Refresh();
            };
            page.Children.Add(SettingRow("Background hex", "Light colours are darkened so text stays readable.", bgBox));
            page.Children.Add(SettingRow("Accent hex", "Used for the active tab and main buttons.", accBox));
            page.Children.Add(applyBtn);
        }

        return page;
    }

    private Control BuildHighlightsPane()
    {
        var s = _host.Settings;
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 8, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        page.Children.Add(new TextBlock { Text = "Highlights", Classes = { "h1" }, Margin = new Thickness(0, 0, 0, 8) });

        var minKills = new ComboBox { MinWidth = 130, ItemsSource = new[] { "1+ kills", "2+ kills", "3+ kills", "4+ kills", "Aces only" }, SelectedIndex = Math.Clamp(s.MinKills - 1, 0, 4) };
        minKills.SelectionChanged += (_, _) =>
        {
            _host.SaveSettings(x => x.MinKills = minKills.SelectedIndex + 1);
            _onStatus("Saved highlight threshold.");
        };
        page.Children.Add(SettingRow("Mark a round as a highlight", "Rounds with at least this many kills are highlighted.", minKills));

        var leadBox = new TextBox { Text = s.LeadSec.ToString("0.0"), Width = 90 };
        leadBox.LostFocus += (_, _) =>
        {
            if (double.TryParse(leadBox.Text, out var v))
            {
                _host.SaveSettings(x => x.LeadSec = v);
                _onStatus("Saved lead time.");
            }
        };
        page.Children.Add(SettingRow("Seconds before first kill", "Default buffer before the opening kill.", leadBox));

        var tailBox = new TextBox { Text = s.TailSec.ToString("0.0"), Width = 90 };
        tailBox.LostFocus += (_, _) =>
        {
            if (double.TryParse(tailBox.Text, out var v))
            {
                _host.SaveSettings(x => x.TailSec = v);
                _onStatus("Saved tail time.");
            }
        };
        page.Children.Add(SettingRow("Seconds after last kill", "Default buffer after the final kill.", tailBox));

        var scanBox = new TextBox { Text = s.ScanLimit.ToString(), Width = 90 };
        scanBox.LostFocus += (_, _) =>
        {
            if (int.TryParse(scanBox.Text, out var v))
            {
                _host.SaveSettings(x => x.ScanLimit = v);
                _onStatus("Saved scan limit.");
            }
        };
        page.Children.Add(SettingRow("Newest demos to read", "How many demos each scan checks (1 to 200).", scanBox));

        var warmupChk = new CheckBox { IsChecked = s.IncludeWarmup };
        warmupChk.IsCheckedChanged += (_, _) =>
        {
            _host.SaveSettings(x => x.IncludeWarmup = warmupChk.IsChecked == true);
            _onStatus("Saved warmup setting.");
        };
        page.Children.Add(SettingRow("Include warmup kills", "Leave off to only read real match rounds.", warmupChk));

        return page;
    }

    private Control BuildSharingPane()
    {
        var s = _host.Settings;
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 8, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        page.Children.Add(new TextBlock { Text = "Sharing", Classes = { "h1" }, Margin = new Thickness(0, 0, 0, 8) });

        var outBox = new TextBox { Text = s.OutputDir, MinWidth = 320 };
        outBox.LostFocus += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(outBox.Text))
            {
                _host.SaveSettings(x => x.OutputDir = outBox.Text.Trim());
                _onStatus("Saved clips folder.");
            }
        };
        page.Children.Add(SettingRow("Clips folder", "Where ClipSharp looks for rendered MP4 files.", outBox));

        var webhookBox = new TextBox { Text = _host.GetDiscordWebhookUrl(), MinWidth = 320, Watermark = "https://discord.com/api/webhooks/..." };
        webhookBox.LostFocus += (_, _) =>
        {
            try
            {
                _host.SetDiscordWebhookUrl(webhookBox.Text ?? "");
                _onStatus("Saved Discord webhook.");
            }
            catch (Exception ex) { _onStatus($"Could not save webhook: {ex.Message}"); }
        };
        page.Children.Add(SettingRow("Discord webhook URL", "Used by Send to Discord on the Clips page.", webhookBox));

        var maxMb = new ComboBox { MinWidth = 110, ItemsSource = new[] { "20 MB", "50 MB", "100 MB" }, SelectedIndex = s.DiscordWebhookMaxMb switch { <= 20 => 0, <= 50 => 1, _ => 2 } };
        maxMb.SelectionChanged += (_, _) =>
        {
            _host.SaveSettings(x => x.DiscordWebhookMaxMb = maxMb.SelectedIndex switch { 0 => 20, 1 => 50, _ => 100 });
            _onStatus("Saved Discord size limit.");
        };
        page.Children.Add(SettingRow("Discord upload limit", "Clips larger than this are compressed before sending.", maxMb));

        return page;
    }

    private Control BuildEnvironmentPane()
    {
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 10, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        page.Children.Add(new TextBlock { Text = "Environment", Classes = { "h1" }, Margin = new Thickness(0, 0, 0, 6) });
        page.Children.Add(EnvRow("Platform", OperatingSystem.IsLinux() ? "Linux (Avalonia + Skia, Native AOT)" : "Other"));
        page.Children.Add(EnvRow("Data folder", SteamEnvironment.GetAppDataDir(create: false)));
        page.Children.Add(EnvRow("Steam", _host.SteamPath ?? "Not found"));
        page.Children.Add(EnvRow("CS2 folder", _host.CsgoDir ?? "Not found"));
        page.Children.Add(EnvRow("FFmpeg", _host.FfmpegPath ?? "Not found (needed for trimming and Discord copies)"));
        page.Children.Add(EnvRow("Archive folder", _host.Pool.ArchiveRoot));
        page.Children.Add(new Border { [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"), Height = 1, Margin = new Thickness(0, 8) });
        page.Children.Add(new TextBlock
        {
            Text = "ClipSharp is not affiliated with Valve Corporation. Everything runs locally on your PC.",
            Classes = { "meta" },
        });
        return page;
    }

    private static Control SettingRow(string title, string desc, Control right) => new Border
    {
        [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
        BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(0, 12),
        Child = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                new StackPanel
                {
                    Spacing = 2,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = title, FontWeight = FontWeight.SemiBold },
                        new TextBlock { Text = desc, Classes = { "meta" }, TextWrapping = TextWrapping.Wrap },
                    }
                },
                new Border { Child = right, VerticalAlignment = VerticalAlignment.Center, [ColumnProperty] = 1 },
            }
        }
    };

    private static Control EnvRow(string label, string value) => new Border
    {
        [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
        BorderThickness = new Thickness(0, 0, 0, 1),
        Padding = new Thickness(0, 9),
        Child = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("150,*"),
            Children =
            {
                new TextBlock { Text = label, Classes = { "meta" }, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = value, Classes = { "path" }, TextWrapping = TextWrapping.Wrap, [ColumnProperty] = 1 },
            }
        }
    };
}
