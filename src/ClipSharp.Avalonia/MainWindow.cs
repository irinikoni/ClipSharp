using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using ClipSharp.Avalonia.Controls;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Win32;

namespace ClipSharp.Avalonia;

public sealed class MainWindow : Window
{
    private static readonly IBrush BgCanvas = new SolidColorBrush(Color.Parse("#0B0E14"));
    private static readonly IBrush BgSurface = new SolidColorBrush(Color.Parse("#111620"));
    private static readonly IBrush BgElevated = new SolidColorBrush(Color.Parse("#171D2A"));
    private static readonly IBrush BorderHair = new SolidColorBrush(Color.Parse("#14FFFFFF"));
    private static readonly IBrush BorderSubtle = new SolidColorBrush(Color.Parse("#263042"));
    private static readonly IBrush TextPri = new SolidColorBrush(Color.Parse("#E8ECF3"));
    private static readonly IBrush TextDim = new SolidColorBrush(Color.Parse("#8792A4"));
    private static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush Emerald = new SolidColorBrush(Color.Parse("#10B981"));
    private static readonly IBrush Cyan = new SolidColorBrush(Color.Parse("#38BDF8"));

    private readonly MatchLedgerStore _ledger;
    private readonly ContentControl _stage = new();
    private readonly TextBox _searchBox = new() { Watermark = "Search...", MinWidth = 190 };
    private readonly ComboBox _minKillsSel = new() { MinWidth = 68 };
    private readonly ComboBox _filterSel = new() { MinWidth = 78 };
    private readonly ComboBox _sortSel = new() { MinWidth = 82 };
    private readonly TextBlock _metaText = new() { Foreground = TextDim, VerticalAlignment = VerticalAlignment.Center, FontSize = 11.5 };
    private readonly TextBlock _demoBadge = new() { Text = "0", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Amber };
    private readonly TextBlock _expBadge = new() { Text = "0", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = TextDim };
    private readonly Dictionary<string, Button> _navBtns = new();
    private string _activeTab = "demos";
    private bool _showCompanionBanner = true;
    private List<MatchRecord> _matches = [];
    private List<FileInfo> _exports = [];

    public MainWindow()
    {
        Title = "ClipSharp";
        Width = 1320;
        Height = 800;
        MinWidth = 940;
        MinHeight = 600;
        Background = BgCanvas;
        SystemDecorations = SystemDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;

        _ledger = new MatchLedgerStore();
        _minKillsSel.ItemsSource = new[] { "All", "3K+", "4K+", "5K" };
        _minKillsSel.SelectedIndex = 0;
        _filterSel.ItemsSource = new[] { "All", "Live", "Vaulted", "Rendered" };
        _filterSel.SelectedIndex = 0;
        _sortSel.ItemsSource = new[] { "Score", "Recent", "Kills" };
        _sortSel.SelectedIndex = 0;

        _searchBox.TextChanged += (_, _) => RenderStage();
        _minKillsSel.SelectionChanged += (_, _) => RenderStage();
        _filterSel.SelectionChanged += (_, _) => RenderStage();
        _sortSel.SelectionChanged += (_, _) => RenderStage();

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        root.Children.Add(BuildHeader());

        var toolbar = BuildToolbar();
        Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);

        var scroller = new ScrollViewer { Content = _stage, Padding = new Thickness(18, 12, 18, 22) };
        Grid.SetRow(scroller, 2);
        root.Children.Add(scroller);
        Content = root;

        Closed += (_, _) => _ledger.Dispose();
        LoadData();
    }

    private Control BuildHeader()
    {
        var bar = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0E131C")),
            BorderBrush = BorderHair,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Height = 40,
            Padding = new Thickness(14, 0, 0, 0),
        };
        bar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is Border or Grid or StackPanel or TextBlock)
                BeginMoveDrag(e);
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto") };

        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) };
        brand.Children.Add(UiIcons.Stroke(UiIcons.Crosshair, "#F59E0B", 16, 1.9));
        brand.Children.Add(new TextBlock
        {
            Text = "CLIPSHARP",
            FontWeight = FontWeight.Bold,
            FontSize = 13.5,
            LetterSpacing = 1.0,
            Foreground = TextPri,
            VerticalAlignment = VerticalAlignment.Center,
        });
        row.Children.Add(brand);

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        tabs.Children.Add(MakeNavTab("demos", "DEMOS", _demoBadge));
        tabs.Children.Add(MakeNavTab("exports", "EXPORTS", _expBadge));
        tabs.Children.Add(MakeNavTab("vault", "ARCHIVE", null));
        tabs.Children.Add(MakeNavTab("settings", "SETTINGS", null));
        Grid.SetColumn(tabs, 1);
        row.Children.Add(tabs);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        right.Children.Add(_metaText);
        right.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(24, 16, 185, 129)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 16, 185, 129)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(9, 3),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = Emerald, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = "Ready", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = TextPri, VerticalAlignment = VerticalAlignment.Center },
                }
            },
        });
        Grid.SetColumn(right, 3);
        row.Children.Add(right);

        var winBtns = new StackPanel { Orientation = Orientation.Horizontal };
        var btnMin = new Button { Content = UiIcons.Stroke(UiIcons.WinMin, "#8792A4", 10, 1.4), Classes = { "win" } };
        btnMin.Click += (_, _) => WindowState = WindowState.Minimized;
        var btnMax = new Button { Content = UiIcons.Stroke(UiIcons.WinMax, "#8792A4", 9.5, 1.3), Classes = { "win" } };
        btnMax.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        var btnClose = new Button { Content = UiIcons.Stroke(UiIcons.WinClose, "#8792A4", 10, 1.4), Classes = { "win", "win-close" } };
        btnClose.Click += (_, _) => Close();
        winBtns.Children.Add(btnMin);
        winBtns.Children.Add(btnMax);
        winBtns.Children.Add(btnClose);
        Grid.SetColumn(winBtns, 4);
        row.Children.Add(winBtns);

        bar.Child = row;
        UpdateNavClasses();
        return bar;
    }

    private Button MakeNavTab(string id, string label, TextBlock? badge)
    {
        Control content = label is { } l && badge != null
            ? new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = l, VerticalAlignment = VerticalAlignment.Center },
                    new Border
                    {
                        Background = new SolidColorBrush(Color.Parse("#1A2232")),
                        BorderBrush = BorderSubtle,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(2),
                        Padding = new Thickness(5, 0),
                        Child = badge,
                    }
                }
            }
            : new TextBlock { Text = label };

        var btn = new Button { Content = content, Classes = { "nav" } };
        btn.Click += (_, _) => SwitchTab(id);
        _navBtns[id] = btn;
        return btn;
    }

    private Control BuildToolbar()
    {
        var bar = new Border
        {
            Background = BgCanvas,
            BorderBrush = BorderHair,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 8),
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var scanBtn = new Button { Content = "Scan", Classes = { "primary" } };
        scanBtn.Click += (_, _) => LoadData();
        left.Children.Add(scanBtn);

        var syncBtn = new Button { Content = "Sync", Classes = { "pill" } };
        syncBtn.Click += (_, _) => LoadData();
        left.Children.Add(syncBtn);

        left.Children.Add(_minKillsSel);
        left.Children.Add(_filterSel);
        left.Children.Add(_sortSel);
        left.Children.Add(_searchBox);
        row.Children.Add(left);

        var clearBtn = new Button { Content = "Clear", Classes = { "rowbtn" } };
        clearBtn.Click += (_, _) =>
        {
            _searchBox.Text = "";
            _minKillsSel.SelectedIndex = 0;
            _filterSel.SelectedIndex = 0;
            _sortSel.SelectedIndex = 0;
            RenderStage();
        };
        Grid.SetColumn(clearBtn, 2);
        row.Children.Add(clearBtn);

        bar.Child = row;
        return bar;
    }

    private void SwitchTab(string tab)
    {
        _activeTab = tab;
        UpdateNavClasses();
        RenderStage();
    }

    private void UpdateNavClasses()
    {
        foreach (var (id, btn) in _navBtns)
            btn.Classes.Set("active", id == _activeTab);
    }

    private void LoadData()
    {
        _matches = _ledger.ListMatches(limit: 250);
        var renderedDir = Path.Combine(SteamEnvironment.GetAppDataDir(create: false), "exports");
        _exports = Directory.Exists(renderedDir)
            ? Directory.EnumerateFiles(renderedDir, "*.mp4", SearchOption.AllDirectories)
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(60)
                .ToList()
            : [];

        var vaulted = _matches.Count(m => !string.IsNullOrEmpty(m.VaultPath));
        _demoBadge.Text = _matches.Count.ToString();
        _expBadge.Text = _exports.Count.ToString();
        _metaText.Text = $"{_matches.Count} demos  ·  {vaulted} vaulted  ·  {(OperatingSystem.IsLinux() ? "Linux" : "Win64 AOT")}";
        RenderStage();
    }

    private void RenderStage()
    {
        _stage.Content = _activeTab switch
        {
            "exports" => BuildExportsView(),
            "vault" => BuildVaultView(),
            "settings" => BuildSettingsView(),
            _ => BuildDemosView(),
        };
    }

    private List<MatchRecord> FilteredMatches()
    {
        IEnumerable<MatchRecord> q = _matches;
        var minK = (_minKillsSel.SelectedItem as string) switch { "3K+" => 3, "4K+" => 4, "5K" => 5, _ => 0 };
        if (minK > 0) q = q.Where(m => m.BestKills >= minK);

        var st = _filterSel.SelectedItem as string;
        if (st == "Live") q = q.Where(m => !string.IsNullOrEmpty(m.DemPath));
        else if (st == "Vaulted") q = q.Where(m => !string.IsNullOrEmpty(m.VaultPath));
        else if (st == "Rendered") q = q.Where(m => string.Equals(m.Status, "rendered", StringComparison.OrdinalIgnoreCase));

        var txt = (_searchBox.Text ?? "").Trim();
        if (txt.Length > 0)
            q = q.Where(m =>
                m.MapName.Contains(txt, StringComparison.OrdinalIgnoreCase) ||
                m.MatchId.Contains(txt, StringComparison.OrdinalIgnoreCase) ||
                m.Status.Contains(txt, StringComparison.OrdinalIgnoreCase));

        return (_sortSel.SelectedItem as string) switch
        {
            "Recent" => q.OrderByDescending(m => m.PlayedAtUtc ?? 0).ToList(),
            "Kills" => q.OrderByDescending(m => m.BestKills).ThenByDescending(m => m.BestScore).ToList(),
            _ => q.OrderByDescending(m => m.BestScore).ThenByDescending(m => m.PlayedAtUtc ?? 0).ToList(),
        };
    }

    private Control BuildDemosView()
    {
        var col = new StackPanel { Spacing = 10 };

        // Companion CoachSharp banner (matches WebView2 amber left-accent strip)
        if (_showCompanionBanner)
        {
            var dismiss = new Button { Content = UiIcons.Stroke(UiIcons.WinClose, "#8792A4", 9, 1.4), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 2), Cursor = new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.Hand) };
            dismiss.Click += (_, _) => { _showCompanionBanner = false; RenderStage(); };

            var openCoach = new Button { Content = "Get CoachSharp", Classes = { "primary" }, Padding = new Thickness(10, 4), FontSize = 11 };
            openCoach.Click += (_, _) => OpenUrl("https://github.com/irinikoni/CoachSharp/releases");
            var openSuite = new Button { Content = "CS2 Suite", Classes = { "rowbtn" } };
            openSuite.Click += (_, _) => OpenUrl("https://github.com/irinikoni/csharp-suite");

            col.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(20, 245, 158, 11)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 245, 158, 11)),
                BorderThickness = new Thickness(3, 1, 1, 1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(12, 8),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Children =
                    {
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                new TextBlock { Text = "Want better clips? Get CoachSharp.", FontWeight = FontWeight.Bold, FontSize = 12, Foreground = TextPri },
                                new TextBlock { Text = "Review deaths, practice recoil patterns, and share your demo archive automatically.", FontSize = 11.5, Foreground = TextDim },
                            }
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 6,
                            [Grid.ColumnProperty] = 1,
                            Children = { openCoach, openSuite, dismiss }
                        }
                    }
                }
            });
        }

        var list = FilteredMatches();
        if (list.Count == 0)
        {
            col.Children.Add(Card(new TextBlock { Text = $"No demos found in {SteamEnvironment.GetAppDataDir(create: false)}.", Foreground = TextDim }));
            return col;
        }

        // Clean tabular header matching WebView2 demos.png
        var tbl = new StackPanel { Spacing = 0 };
        tbl.Children.Add(new Border
        {
            BorderBrush = BorderHair,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("220,76,90,*,130,Auto"),
                Children =
                {
                    new TextBlock { Text = "MATCH", Classes = { "title" } },
                    new TextBlock { Text = "KILLS", Classes = { "title" }, [Grid.ColumnProperty] = 1 },
                    new TextBlock { Text = "SCORE", Classes = { "title" }, [Grid.ColumnProperty] = 2 },
                    new TextBlock { Text = "STORAGE & STATUS", Classes = { "title" }, [Grid.ColumnProperty] = 3 },
                    new TextBlock { Text = "DATE", Classes = { "title" }, [Grid.ColumnProperty] = 4 },
                    new TextBlock { Text = "ACTIONS", Classes = { "title" }, [Grid.ColumnProperty] = 5 },
                }
            }
        });

        foreach (var m in list.Take(80))
        {
            var isVault = !string.IsNullOrEmpty(m.VaultPath);
            var hasDem = !string.IsNullOrEmpty(m.DemPath);
            var isRendered = string.Equals(m.Status, "rendered", StringComparison.OrdinalIgnoreCase);
            var dt = m.PlayedAtUtc.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(m.PlayedAtUtc.Value).ToLocalTime().ToString("MM-dd HH:mm")
                : "—";

            var kLbl = m.BestKills >= 5 ? "5K" : m.BestKills >= 3 ? $"{m.BestKills}K" : "—";
            var kCol = m.BestKills >= 5 ? Amber : m.BestKills == 4 ? TextPri : TextDim;
            var kBg = m.BestKills >= 5 ? Color.FromArgb(30, 245, 158, 11) : Color.FromArgb(22, 148, 163, 184);

            var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            if (isVault) badges.Children.Add(TagPill("VAULT", "#38BDF8"));
            else if (hasDem) badges.Children.Add(TagPill("LIVE", "#10B981"));
            if (isRendered) badges.Children.Add(TagPill("✓", "#10B981"));

            var openBtn = new Button { Content = "Open Folder", Classes = { "rowbtn" } };
            openBtn.Click += (_, _) =>
            {
                var target = !string.IsNullOrEmpty(m.DemPath) ? Path.GetDirectoryName(m.DemPath)
                    : !string.IsNullOrEmpty(m.VaultPath) ? Path.GetDirectoryName(m.VaultPath)
                    : SteamEnvironment.GetAppDataDir(create: false);
                if (!string.IsNullOrEmpty(target)) OpenWithShell(target);
            };

            tbl.Children.Add(new Border
            {
                BorderBrush = BorderHair,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(12, 9),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("220,76,90,*,130,Auto"),
                    Children =
                    {
                        new StackPanel
                        {
                            Spacing = 4,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                new TextBlock { Text = DemoAnalyzer.PrettyMapName(m.MapName), FontWeight = FontWeight.Bold, FontSize = 12.5, Foreground = TextPri },
                                badges,
                            }
                        },
                        new Border
                        {
                            Background = new SolidColorBrush(kBg),
                            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(3),
                            Padding = new Thickness(8, 2),
                            HorizontalAlignment = HorizontalAlignment.Left,
                            VerticalAlignment = VerticalAlignment.Center,
                            [Grid.ColumnProperty] = 1,
                            Child = new TextBlock { Text = kLbl, FontSize = 11.5, FontWeight = FontWeight.Bold, Foreground = kCol, Classes = { "mono" } },
                        },
                        new TextBlock { Text = m.BestScore > 0 ? m.BestScore.ToString() : "—", Foreground = TextPri, FontSize = 12, Classes = { "mono" }, VerticalAlignment = VerticalAlignment.Center, [Grid.ColumnProperty] = 2 },
                        new TextBlock
                        {
                            Text = isVault ? "Compressed (.dem.gz) in Vault" : hasDem ? "Live .dem ready to scan/render" : m.Status,
                            Foreground = isVault ? Cyan : TextDim,
                            FontSize = 11.5,
                            VerticalAlignment = VerticalAlignment.Center,
                            [Grid.ColumnProperty] = 3,
                        },
                        new TextBlock { Text = dt, Foreground = TextDim, FontSize = 11.5, Classes = { "mono" }, VerticalAlignment = VerticalAlignment.Center, [Grid.ColumnProperty] = 4 },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, [Grid.ColumnProperty] = 5, Children = { openBtn } },
                    }
                }
            });
        }

        col.Children.Add(new Border
        {
            Background = BgSurface,
            BorderBrush = BorderHair,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Child = tbl,
        });
        return col;
    }

    private Control BuildExportsView()
    {
        var col = new StackPanel { Spacing = 10 };
        col.Children.Add(Card(new StackPanel
        {
            Spacing = 3,
            Children =
            {
                new TextBlock { Text = "EXPORTS (ZERO-BLOAT OS PLAYER)", Classes = { "title" } },
                new TextBlock { Text = $"{_exports.Count} rendered MP4 clip(s) found. Plays in your default OS video player with zero LibVLC bloat.", Foreground = TextDim, FontSize = 12 },
            }
        }));
        foreach (var fi in _exports)
        {
            var openBtn = new Button { Content = "Play ↗", Classes = { "pill", "active" } };
            openBtn.Click += (_, _) => OpenWithShell(fi.FullName);
            col.Children.Add(Card(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,90,Auto"),
                Children =
                {
                    new TextBlock { Text = fi.Name, Foreground = TextPri, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = $"{fi.Length / 1048576.0:0.0} MB", Foreground = Cyan, Classes = { "mono" }, [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center },
                    new Border { Child = openBtn, [Grid.ColumnProperty] = 2 },
                }
            }));
        }
        return col;
    }

    private Control BuildVaultView()
    {
        var col = new StackPanel { Spacing = 10 };
        var vaulted = _matches.Where(m => !string.IsNullOrEmpty(m.VaultPath)).ToList();
        var live = _matches.Where(m => !string.IsNullOrEmpty(m.DemPath)).ToList();
        col.Children.Add(Card(new StackPanel
        {
            Spacing = 5,
            Children =
            {
                new TextBlock { Text = "DEMO VAULT & ARCHIVE", Classes = { "title" } },
                new TextBlock { Text = $"Live .dem files: {live.Count}   ·   Vaulted (.dem.gz): {vaulted.Count}", Foreground = TextPri, FontSize = 12.5, Classes = { "mono" } },
                new TextBlock { Text = $"Shared DB directory: {SteamEnvironment.GetAppDataDir(create: false)}", Foreground = TextDim, FontSize = 11.5 },
            }
        }));
        foreach (var m in vaulted.Take(50))
        {
            col.Children.Add(Card(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("140,*,Auto"),
                Children =
                {
                    new TextBlock { Text = DemoAnalyzer.PrettyMapName(m.MapName), FontWeight = FontWeight.Bold, Foreground = TextPri },
                    new TextBlock { Text = Path.GetFileName(m.VaultPath), Foreground = Cyan, Classes = { "mono" }, FontSize = 11.5, [Grid.ColumnProperty] = 1 },
                    new TextBlock { Text = $"SHA256 {(m.VaultSha256?.Length >= 10 ? m.VaultSha256[..10] : "—")}", Foreground = TextDim, Classes = { "mono" }, FontSize = 11, [Grid.ColumnProperty] = 2 },
                }
            }));
        }
        return col;
    }

    private Control BuildSettingsView()
    {
        var steam = SteamEnvironment.FindSteamPath();
        var csgo = SteamEnvironment.FindCsgoDir(steam);
        return new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Card(new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock { Text = "ENVIRONMENT", Classes = { "title" } },
                        new TextBlock { Text = $"Platform: {(OperatingSystem.IsLinux() ? "Linux" : "Windows")} (Native AOT · Avalonia Skia)", Foreground = TextPri },
                        new TextBlock { Text = $"AppData / XDG: {SteamEnvironment.GetAppDataDir(create: false)}", Foreground = TextDim, Classes = { "mono" }, FontSize = 11.5 },
                        new TextBlock { Text = $"Steam path: {steam ?? "Not detected"}", Foreground = TextDim, Classes = { "mono" }, FontSize = 11.5 },
                        new TextBlock { Text = $"CS2 csgo dir: {csgo ?? "Not detected"}", Foreground = TextDim, Classes = { "mono" }, FontSize = 11.5 },
                    }
                }),
                Card(new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = "CS# SUITE COMPANION", Classes = { "title" } },
                        new TextBlock { Text = "Pair ClipSharp with CoachSharp to track Score, Role badges, H1/H2 splits, Utility Belt audits, and radar heatmaps from the same matches.db.", Foreground = Amber, TextWrapping = TextWrapping.Wrap },
                    }
                }),
            }
        };
    }

    private static void OpenWithShell(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            else
                Process.Start("xdg-open", path);
        }
        catch { }
    }

    private static void OpenUrl(string url) => OpenWithShell(url);

    private static Border TagPill(string text, string hex)
    {
        var c = Color.Parse(hex);
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(26, c.R, c.G, c.B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, c.R, c.G, c.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(5, 0),
            Child = new TextBlock { Text = text, FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(c), Classes = { "mono" } },
        };
    }

    private static Border Card(Control child) => new()
    {
        Background = BgSurface,
        BorderBrush = BorderHair,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(3),
        Padding = new Thickness(12, 10),
        Child = child,
    };
}
