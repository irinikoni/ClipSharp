using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Win32;

namespace ClipSharp.Avalonia;

public sealed class MainWindow : Window
{
    private static readonly IBrush BgCanvas = new SolidColorBrush(Color.Parse("#0B0E14"));
    private static readonly IBrush BgSurface = new SolidColorBrush(Color.Parse("#11151E"));
    private static readonly IBrush BgElevated = new SolidColorBrush(Color.Parse("#161B26"));
    private static readonly IBrush BorderHair = new SolidColorBrush(Color.Parse("#242B3A"));
    private static readonly IBrush TextPri = new SolidColorBrush(Color.Parse("#E6EDF3"));
    private static readonly IBrush TextDim = new SolidColorBrush(Color.Parse("#8B96A8"));
    private static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#F5A623"));
    private static readonly IBrush Emerald = new SolidColorBrush(Color.Parse("#34D399"));
    private static readonly IBrush Cyan = new SolidColorBrush(Color.Parse("#4FD1C5"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#F87171"));

    private readonly MatchLedgerStore _ledger;
    private readonly ContentControl _stage = new();
    private readonly TextBox _searchBox = new() { Watermark = "Filter map or match id…", MinWidth = 220 };
    private readonly TextBlock _metaText = new() { Foreground = TextDim, VerticalAlignment = VerticalAlignment.Center, FontSize = 11.5 };
    private readonly Dictionary<string, Button> _navBtns = new();
    private string _activeTab = "demos";
    private List<MatchRecord> _matches = [];

    public MainWindow()
    {
        Title = "ClipSharp (Avalonia · Cross-Platform)";
        Width = 1320;
        Height = 820;
        MinWidth = 920;
        MinHeight = 600;
        Background = BgCanvas;

        _ledger = new MatchLedgerStore();
        _searchBox.TextChanged += (_, _) => RenderStage();

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        root.Children.Add(BuildHeader());

        var bar = new Border { Background = BgCanvas, BorderBrush = BorderHair, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(16, 8) };
        var barRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var refresh = new Button { Content = "Refresh", Classes = { "pill" } };
        refresh.Click += (_, _) => LoadData();
        left.Children.Add(refresh);
        left.Children.Add(_searchBox);
        barRow.Children.Add(left);
        Grid.SetColumn(_metaText, 2);
        barRow.Children.Add(_metaText);
        bar.Child = barRow;
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        var scroller = new ScrollViewer { Content = _stage, Padding = new Thickness(16, 12, 16, 20) };
        Grid.SetRow(scroller, 2);
        root.Children.Add(scroller);
        Content = root;

        Closed += (_, _) => _ledger.Dispose();
        LoadData();
    }

    private Control BuildHeader()
    {
        var bar = new Border { Background = BgSurface, BorderBrush = BorderHair, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(16, 0) };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
        row.Children.Add(new TextBlock
        {
            Text = "CLIPSHARP",
            FontWeight = FontWeight.Bold,
            FontSize = 14,
            Foreground = TextPri,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 20, 0),
        });

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (var (id, lbl) in new[] { ("demos", "DEMOS"), ("highlights", "HIGHLIGHTS"), ("exports", "EXPORTS"), ("vault", "ARCHIVE & VAULT"), ("settings", "SETTINGS") })
        {
            var btn = new Button { Content = lbl, Classes = { "nav" } };
            btn.Click += (_, _) => SwitchTab(id);
            _navBtns[id] = btn;
            tabs.Children.Add(btn);
        }
        Grid.SetColumn(tabs, 1);
        row.Children.Add(tabs);

        row.Children.Add(new TextBlock
        {
            Text = OperatingSystem.IsLinux() ? "LINUX" : "WINDOWS",
            FontSize = 10,
            Foreground = Cyan,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            [Grid.ColumnProperty] = 3,
        });
        bar.Child = row;
        UpdateNavClasses();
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
        var vaulted = _matches.Count(m => !string.IsNullOrEmpty(m.VaultPath));
        _metaText.Text = $"{_matches.Count} demos · {vaulted} vaulted";
        RenderStage();
    }

    private void RenderStage()
    {
        _stage.Content = _activeTab switch
        {
            "highlights" => BuildHighlightsView(),
            "exports" => BuildExportsView(),
            "vault" => BuildVaultView(),
            "settings" => BuildSettingsView(),
            _ => BuildDemosView(),
        };
    }

    private IEnumerable<MatchRecord> FilteredMatches()
    {
        var q = (_searchBox.Text ?? "").Trim();
        if (q.Length == 0) return _matches;
        return _matches.Where(m =>
            m.MapName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            m.MatchId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            m.Status.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private Control BuildDemosView()
    {
        var col = new StackPanel { Spacing = 8 };
        var list = FilteredMatches().ToList();
        if (list.Count == 0)
            return Card(new TextBlock { Text = $"No demos found in {SteamEnvironment.GetAppDataDir(create: false)}.", Foreground = TextDim });

        var kpis = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var (lbl, val, colr) in new[]
        {
            ("SCANNED DEMOS", $"{_matches.Count}", TextPri),
            ("VAULTED (.DEM.GZ)", $"{_matches.Count(m => !string.IsNullOrEmpty(m.VaultPath))}", Cyan),
            ("HIGHLIGHT MATCHES", $"{_matches.Count(m => m.BestKills >= 3)}", Amber),
            ("RENDERED", $"{_matches.Count(m => string.Equals(m.Status, "rendered", StringComparison.OrdinalIgnoreCase))}", Emerald),
        })
        {
            kpis.Children.Add(new Border
            {
                Background = BgSurface,
                BorderBrush = BorderHair,
                BorderThickness = new Thickness(0, 0, 1, 1),
                Padding = new Thickness(12, 8),
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = lbl, FontSize = 10, Foreground = TextDim, FontWeight = FontWeight.Bold },
                        new TextBlock { Text = val, FontSize = 18, FontWeight = FontWeight.Bold, Foreground = colr },
                    }
                }
            });
        }
        col.Children.Add(kpis);

        foreach (var m in list.Take(60))
        {
            var isVault = !string.IsNullOrEmpty(m.VaultPath);
            var hasDem = !string.IsNullOrEmpty(m.DemPath);
            var dt = m.PlayedAtUtc.HasValue
                ? DateTimeOffset.FromUnixTimeSeconds(m.PlayedAtUtc.Value).ToLocalTime().ToString("MMM d, yyyy")
                : "";
            var hlTag = m.BestKills >= 5 ? "ACE" : m.BestKills >= 3 ? $"{m.BestKills}K" : "—";
            col.Children.Add(Card(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("150,90,90,*,Auto"),
                Children =
                {
                    new TextBlock { Text = DemoAnalyzer.PrettyMapName(m.MapName), FontWeight = FontWeight.Bold, Foreground = TextPri, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = hlTag, Foreground = m.BestKills >= 5 ? Emerald : m.BestKills >= 3 ? Amber : TextDim, FontWeight = FontWeight.Bold, [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = m.Status.ToUpperInvariant(), Foreground = m.Status == "rendered" ? Emerald : TextDim, FontSize = 11, [Grid.ColumnProperty] = 2, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = $"{(isVault ? "Vaulted (.dem.gz)" : hasDem ? "Live .dem" : "No file")}  ·  {dt}", Foreground = isVault ? Cyan : TextDim, FontSize = 11.5, [Grid.ColumnProperty] = 3, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = m.MatchId, Foreground = TextDim, FontSize = 10.5, [Grid.ColumnProperty] = 4, VerticalAlignment = VerticalAlignment.Center },
                }
            }));
        }
        return col;
    }

    private Control BuildHighlightsView()
    {
        var col = new StackPanel { Spacing = 8 };
        col.Children.Add(Card(new TextBlock
        {
            Text = OperatingSystem.IsLinux()
                ? "Linux mode: highlight ledger & tick nudges are available. Automated CS2 video capture uses the Windows capture pipeline."
                : "Multi-kill highlight ledger (3K+ / ACE). Use the Windows WebView2 build or CLI for live CS2 capture.",
            Foreground = TextDim,
            TextWrapping = TextWrapping.Wrap,
        }));

        foreach (var m in _matches.Where(x => x.BestKills >= 3).OrderByDescending(x => x.BestKills).ThenByDescending(x => x.PlayedAtUtc))
        {
            col.Children.Add(Card(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("70,150,90,*"),
                Children =
                {
                    new TextBlock { Text = m.BestKills >= 5 ? "ACE" : $"{m.BestKills}K", Foreground = m.BestKills >= 5 ? Emerald : Amber, FontWeight = FontWeight.Bold },
                    new TextBlock { Text = DemoAnalyzer.PrettyMapName(m.MapName), Foreground = TextPri, FontWeight = FontWeight.SemiBold, [Grid.ColumnProperty] = 1 },
                    new TextBlock { Text = $"Score {m.BestScore}", Foreground = Cyan, [Grid.ColumnProperty] = 2 },
                    new TextBlock { Text = m.MatchId, Foreground = TextDim, FontSize = 11, [Grid.ColumnProperty] = 3 },
                }
            }));
        }
        return col;
    }

    private Control BuildExportsView()
    {
        var col = new StackPanel { Spacing = 8 };
        var renderedDir = Path.Combine(SteamEnvironment.GetAppDataDir(create: false), "exports");
        var files = Directory.Exists(renderedDir)
            ? Directory.EnumerateFiles(renderedDir, "*.mp4", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).Take(40).ToList()
            : [];
        col.Children.Add(Card(new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "EXPORTS (ZERO-BLOAT OS PLAYER)", Classes = { "title" } },
                new TextBlock { Text = $"{files.Count} rendered MP4 clip(s) found. Click Open to play in your system player (zero LibVLC bloat).", Foreground = TextDim, TextWrapping = TextWrapping.Wrap },
            }
        }));
        foreach (var f in files)
        {
            var fi = new FileInfo(f);
            var openBtn = new Button { Content = "Play ↗", Classes = { "pill", "active" } };
            openBtn.Click += (_, _) => OpenWithShell(f);
            col.Children.Add(Card(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,90,Auto"),
                Children =
                {
                    new TextBlock { Text = fi.Name, Foreground = TextPri, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = $"{fi.Length / 1048576.0:0.0} MB", Foreground = Cyan, [Grid.ColumnProperty] = 1, VerticalAlignment = VerticalAlignment.Center },
                    new Border { Child = openBtn, [Grid.ColumnProperty] = 2 },
                }
            }));
        }
        return col;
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

    private Control BuildVaultView()
    {
        var col = new StackPanel { Spacing = 10 };
        var vaulted = _matches.Where(m => !string.IsNullOrEmpty(m.VaultPath)).ToList();
        var live = _matches.Where(m => !string.IsNullOrEmpty(m.DemPath)).ToList();
        col.Children.Add(Card(new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = "DEMO VAULT & ARCHIVE", Classes = { "title" } },
                new TextBlock { Text = $"Live .dem files: {live.Count}  ·  Vaulted (.dem.gz): {vaulted.Count}", Foreground = TextPri },
                new TextBlock { Text = $"Shared DB directory: {SteamEnvironment.GetAppDataDir(create: false)}", Foreground = TextDim, FontSize = 11.5 },
            }
        }));
        foreach (var m in vaulted.Take(40))
        {
            col.Children.Add(Card(new TextBlock
            {
                Text = $"{DemoAnalyzer.PrettyMapName(m.MapName)} · {Path.GetFileName(m.VaultPath)} · SHA256 {(m.VaultSha256?.Length >= 10 ? m.VaultSha256[..10] : "—")}",
                Foreground = Cyan,
                FontSize = 12,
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
                        new TextBlock { Text = $"Platform: {(OperatingSystem.IsLinux() ? "Linux" : "Windows")}", Foreground = TextPri },
                        new TextBlock { Text = $"AppData / XDG: {SteamEnvironment.GetAppDataDir(create: false)}", Foreground = TextDim },
                        new TextBlock { Text = $"Steam path: {steam ?? "Not detected"}", Foreground = TextDim },
                        new TextBlock { Text = $"CS2 csgo dir: {csgo ?? "Not detected"}", Foreground = TextDim },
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

    private static Border Card(Control child) => new()
    {
        Background = BgSurface,
        BorderBrush = BorderHair,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(12, 9),
        Child = child,
    };
}
