using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using ClipSharp.Core.Demos;

namespace ClipSharp.Avalonia.Views;

/// <summary>
/// Port of ClipSharp's Highlights page: match library rail on the left, one match with its
/// clickable round strip on the right, and a sortable Best Rounds table across all matches.
/// </summary>
public sealed class HighlightsView : Grid
{
    private readonly LinuxClipSharpHost _host;
    private readonly Action<string> _onStatus;
    private readonly Action<string?> _onMapChanged;
    private readonly Action _onSelectionChanged;
    private readonly HashSet<string> _selectedHighlights;
    private readonly Func<Task> _onScan;
    private readonly TopLevel _topLevel;

    private readonly StackPanel _railList = new() { Spacing = 0 };
    private readonly ContentControl _mainContent = new();
    private readonly TextBlock _railNote = new() { Classes = { "meta" }, TextWrapping = TextWrapping.Wrap, FontSize = 12 };

    private string? _openMatchId;
    private int? _openRound;
    private bool _showBest;
    private int _bestMinKills = 3;
    private string _bestFilter = "all";
    private string _bestSort = "score";
    private string _bestSearch = "";

    public HighlightsView(
        LinuxClipSharpHost host,
        TopLevel topLevel,
        HashSet<string> selectedHighlights,
        Action<string> onStatus,
        Action<string?> onMapChanged,
        Action onSelectionChanged,
        Func<Task> onScan)
    {
        _host = host;
        _topLevel = topLevel;
        _selectedHighlights = selectedHighlights;
        _onStatus = onStatus;
        _onMapChanged = onMapChanged;
        _onSelectionChanged = onSelectionChanged;
        _onScan = onScan;

        ColumnDefinitions = new ColumnDefinitions("268,*");

        var rail = BuildRail();
        Children.Add(rail);

        var scroller = new ScrollViewer { Content = _mainContent };
        SetColumn(scroller, 1);
        Children.Add(scroller);
    }

    public void Refresh()
    {
        if (!_showBest && (_openMatchId == null || _host.Matches.All(m => m.MatchId != _openMatchId)))
        {
            var first = _host.Matches.FirstOrDefault();
            _openMatchId = first?.MatchId;
            _openRound = PickBestRound(first);
        }

        RenderRail();
        if (_showBest)
        {
            _onMapChanged(null);
            _mainContent.Content = BuildBestRoundsPage();
        }
        else if (_openMatchId != null)
        {
            var m = _host.Matches.FirstOrDefault(x => x.MatchId == _openMatchId);
            _onMapChanged(m?.MapName);
            _mainContent.Content = m != null ? BuildMatchPage(m) : BuildEmptyState();
        }
        else
        {
            _onMapChanged(null);
            _mainContent.Content = BuildEmptyState();
        }
    }

    private Control BuildRail()
    {
        var border = new Border
        {
            [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgTop"),
            [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
            BorderThickness = new Thickness(0, 0, 1, 0),
        };

        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        grid.Children.Add(new ScrollViewer { Content = _railList });

        var foot = new Border
        {
            [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 10),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    _railNote,
                    CreateAddDemosButton(),
                }
            }
        };
        SetRow(foot, 1);
        grid.Children.Add(foot);
        border.Child = grid;
        return border;
    }

    private Button CreateAddDemosButton()
    {
        var btn = new Button { Content = "Add demo files", Classes = { "link" }, HorizontalAlignment = HorizontalAlignment.Left };
        btn.Click += async (_, _) =>
        {
            var files = await _topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Add CS2 demo files",
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("CS2 Demos") { Patterns = ["*.dem"] }],
            });
            var paths = files.Select(f => f.TryGetLocalPath()).Where(p => !string.IsNullOrEmpty(p)).Cast<string>().ToList();
            if (paths.Count == 0) return;
            var imported = _host.ImportDemos(paths);
            _onStatus($"Added {imported.Count} {(imported.Count == 1 ? "demo" : "demos")}. Reading...");
            await _onScan();
        };
        return btn;
    }

    private void RenderRail()
    {
        _railList.Children.Clear();

        var allBtn = new Button
        {
            Content = new TextBlock { Text = "Best rounds of all matches", FontWeight = FontWeight.SemiBold, FontSize = 13.5 },
            Classes = { "rail-item" },
            Padding = new Thickness(14, 11),
        };
        allBtn.Classes.Set("active", _showBest);
        allBtn.Click += (_, _) => { _showBest = true; Refresh(); };
        _railList.Children.Add(allBtn);

        string lastDay = "";
        foreach (var m in _host.Matches)
        {
            var day = FormatDay(m.MtimeUnix);
            if (day != lastDay)
            {
                lastDay = day;
                _railList.Children.Add(new TextBlock
                {
                    Text = day,
                    Classes = { "meta" },
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(14, 12, 12, 4),
                });
            }

            var stars = StarsOf(m).Count;
            var isVaulted = !string.IsNullOrEmpty(m.VaultPath);
            var sub = stars > 0
                ? $"{stars} {(stars == 1 ? "highlight" : "highlights")}"
                : isVaulted ? "Compressed" : "No highlights";

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("52,*,Auto"),
                Children =
                {
                    MakeMapThumb(m.MapName, 52, 32),
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Spacing = 1,
                        [ColumnProperty] = 1,
                        Children =
                        {
                            new TextBlock { Text = m.MapDisplay, FontWeight = FontWeight.SemiBold, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = sub, Classes = { "meta" }, FontSize = 12 },
                        }
                    },
                    BuildMatchScoreText(m),
                }
            };

            var itemBtn = new Button { Content = row, Classes = { "rail-item" } };
            itemBtn.Classes.Set("active", !_showBest && m.MatchId == _openMatchId);
            itemBtn.Click += (_, _) =>
            {
                _showBest = false;
                _openMatchId = m.MatchId;
                _openRound = PickBestRound(m);
                Refresh();
            };
            _railList.Children.Add(itemBtn);
        }

        _railNote.Text = _host.Matches.Count == 0
            ? "No matches yet."
            : $"{_host.Matches.Count} {(_host.Matches.Count == 1 ? "match" : "matches")}";
    }

    private Control BuildMatchScoreText(MatchView m)
    {
        var score = ComputeScore(m);
        if (score == null) return new TextBlock { Text = "", [ColumnProperty] = 2 };
        var tb = new TextBlock
        {
            Text = $"{score.Value.Us} : {score.Value.Them}",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            [ColumnProperty] = 2,
        };
        tb[!TextBlock.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(score.Value.Us < score.Value.Them ? "Bad" : "Good");
        return tb;
    }

    private Control BuildEmptyState()
    {
        var scanBtn = new Button { Content = "Check for new matches", Classes = { "btn-primary" } };
        scanBtn.Click += async (_, _) => await _onScan();

        return new StackPanel
        {
            Margin = new Thickness(32, 40),
            Spacing = 12,
            MaxWidth = 560,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children =
            {
                new TextBlock { Text = "No matches read yet", Classes = { "h1" } },
                new TextBlock
                {
                    Text = "ClipSharp scans CS2 demo files from Steam or your archive folder. On Linux, you can review rounds, adjust clip windows, compress old demos, and share clips; automated CS2 video capture stays Windows-only.",
                    Classes = { "meta" },
                    TextWrapping = TextWrapping.Wrap,
                },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { scanBtn, CreateAddDemosButton() } },
            }
        };
    }

    private Control BuildMatchPage(MatchView m)
    {
        var page = new StackPanel { Spacing = 0 };
        var score = ComputeScore(m);
        var scoreText = score != null
            ? $"{(score.Value.Us > score.Value.Them ? "Won" : score.Value.Us < score.Value.Them ? "Lost" : "Draw")} {score.Value.Us} : {score.Value.Them}, {FormatDay(m.MtimeUnix)} {FormatTime(m.MtimeUnix)}"
            : $"{FormatDay(m.MtimeUnix)} {FormatTime(m.MtimeUnix)}";

        // Hero banner with faded map art
        var heroGrid = new Grid { Height = 132 };
        var art = MakeMapThumb(m.MapName, double.NaN, 132);
        art.Opacity = 0.24;
        heroGrid.Children.Add(art);
        heroGrid.Children.Add(new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(200, 20, 16, 12), 0),
                    new GradientStop(Color.FromArgb(40, 20, 16, 12), 1),
                ]
            }
        });
        var heroText = new StackPanel
        {
            Margin = new Thickness(28, 22, 28, 18),
            VerticalAlignment = VerticalAlignment.Bottom,
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = m.MapDisplay, Classes = { "hero" } },
                new TextBlock { Text = scoreText, Classes = { "meta" }, FontSize = 14 },
            }
        };
        if (!string.IsNullOrEmpty(m.VaultPath))
            heroText.Children.Add(new TextBlock { Text = "Demo compressed to save disk space. Restore it in Storage before making clips.", [!TextBlock.ForegroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Warn"), FontSize = 12.5 });
        heroGrid.Children.Add(heroText);
        page.Children.Add(heroGrid);

        var body = new StackPanel { Margin = new Thickness(28, 20, 28, 36), Spacing = 18 };

        // Rounds strip header
        var stars = StarsOf(m);
        var unaddedStars = stars.Where(h => !_selectedHighlights.Contains(h.Id)).ToList();
        var roundsHead = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        roundsHead.Children.Add(new TextBlock { Text = "Rounds", Classes = { "h2" }, VerticalAlignment = VerticalAlignment.Center });
        var hasResults = m.Rounds.Any(r => r.Won.HasValue);
        roundsHead.Children.Add(new TextBlock
        {
            Text = hasResults ? "Lighter is won, darker is lost, highlighted means highlight" : "Each small bar is a kill",
            Classes = { "meta" },
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            [ColumnProperty] = 1,
        });
        if (stars.Count > 0)
        {
            var addAll = new Button
            {
                Content = unaddedStars.Count > 0
                    ? (stars.Count == 1 ? "Add the highlight to list" : $"Add all {stars.Count} highlights to list")
                    : "Highlights are in your list",
                Classes = { "link" },
                IsEnabled = unaddedStars.Count > 0,
                [ColumnProperty] = 2,
            };
            addAll.Click += (_, _) =>
            {
                foreach (var h in unaddedStars) _selectedHighlights.Add(h.Id);
                _onSelectionChanged();
                Refresh();
            };
            roundsHead.Children.Add(addAll);
        }
        body.Children.Add(roundsHead);

        // Round strip
        if (m.Rounds.Count > 0)
        {
            var strip = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var r in m.Rounds)
            {
                var h = HighlightOf(m, r.Round);
                var isStar = h != null && h.KillsCount >= _host.Settings.MinKills;
                var listed = h != null && _selectedHighlights.Contains(h.Id);
                var isSelected = r.Round == _openRound;

                var content = new StackPanel
                {
                    Spacing = 2,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = isStar ? (r.Kills >= 5 ? "Ace" : $"{r.Kills}K") : (r.Kills > 0 ? new string('|', Math.Min(r.Kills, 5)) : " "),
                            FontSize = isStar ? 11.5 : 10,
                            FontWeight = FontWeight.Bold,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Foreground = isStar
                                ? (Brush)(Application.Current?.Resources["OnAccent"] ?? Brushes.Black)
                                : (Brush)(Application.Current?.Resources["Head"] ?? Brushes.White),
                        },
                        new TextBlock
                        {
                            Text = listed ? $"{r.Round}*" : r.Round.ToString(),
                            FontSize = 10.5,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Opacity = 0.85,
                            Foreground = isStar
                                ? (Brush)(Application.Current?.Resources["OnAccent"] ?? Brushes.Black)
                                : (Brush)(Application.Current?.Resources["Muted"] ?? Brushes.Gray),
                        },
                    }
                };

                var btn = new Button
                {
                    Content = content,
                    Width = isStar ? 48 : 34,
                    Height = 44,
                    Margin = new Thickness(r.Round == 13 ? 10 : 0, 0, 3, 4),
                    IsEnabled = h != null,
                    Classes = { "rd" },
                };
                if (r.Won == true) btn.Classes.Add("won");
                if (isStar) btn.Classes.Add("star");
                if (isSelected) btn.Classes.Add("selected");
                ToolTip.SetTip(btn, $"Round {r.Round}{(r.Won == true ? ", won" : r.Won == false ? ", lost" : "")}, {r.Kills} kills");
                btn.Click += (_, _) => { _openRound = r.Round; Refresh(); };
                strip.Children.Add(btn);
            }
            body.Children.Add(strip);
        }
        else if (m.Highlights.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "Click \"Check for new matches\" to read round details for this demo.",
                Classes = { "meta" },
            });
        }

        // Open round detail
        var openH = _openRound.HasValue ? HighlightOf(m, _openRound.Value) : null;
        if (openH != null)
        {
            body.Children.Add(BuildRoundDetail(m, openH));
        }
        else if (m.Rounds.Count > 0)
        {
            body.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = "Pick a round", Classes = { "h2" } },
                    new TextBlock { Text = "Rounds without a kill can't be made into a clip.", Classes = { "meta" } },
                }
            });
        }

        page.Children.Add(body);
        return page;
    }

    private Control BuildRoundDetail(MatchView m, HighlightItem h)
    {
        var listed = _selectedHighlights.Contains(h.Id);
        var nudge = _host.GetNudge(h.Id);
        var rate = h.TickRate > 0 ? h.TickRate : 64.0;
        var lead = (h.FirstKillTick - h.StartTick) / rate;
        var tail = (h.EndTick - h.LastKillTick) / rate;

        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(new Border
        {
            [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
            Height = 1,
        });

        var title = h.KillsCount >= 5 ? "ace" : $"{h.KillsCount} {(h.KillsCount == 1 ? "kill" : "kills")}";
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(new StackPanel
        {
            Spacing = 3,
            Children =
            {
                new TextBlock { Text = $"Round {h.Round}: {title}", Classes = { "h2" } },
                new TextBlock
                {
                    Text = $"{h.HsCount} of {h.KillsCount} headshots, ~{Math.Round(h.EstDurationS)} s clip, by {h.PlayerName}",
                    Classes = { "meta" },
                }
            }
        });
        var listBtn = new Button { Content = listed ? "Remove from list" : "Add to list", Classes = { listed ? "btn" : "btn-primary" } };
        listBtn.Click += (_, _) =>
        {
            if (!_selectedHighlights.Add(h.Id)) _selectedHighlights.Remove(h.Id);
            _onSelectionChanged();
            Refresh();
        };
        SetColumn(listBtn, 1);
        top.Children.Add(listBtn);
        panel.Children.Add(top);

        // Clip lead/tail adjuster (saved to settings.json HighlightNudges)
        var cutRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        cutRow.Children.Add(new TextBlock { Text = $"Starts {lead:0.0} s before first kill", Classes = { "meta" }, VerticalAlignment = VerticalAlignment.Center });
        cutRow.Children.Add(MakeNudgeBtn("-1 s", () => { _host.SetNudge(h.Id, nudge.PreDeltaS - 1, nudge.PostDeltaS); _host.LoadFromLedger(); Refresh(); }));
        cutRow.Children.Add(MakeNudgeBtn("+1 s", () => { _host.SetNudge(h.Id, nudge.PreDeltaS + 1, nudge.PostDeltaS); _host.LoadFromLedger(); Refresh(); }));
        cutRow.Children.Add(new TextBlock { Text = $"   Ends {tail:0.0} s after last kill", Classes = { "meta" }, VerticalAlignment = VerticalAlignment.Center });
        cutRow.Children.Add(MakeNudgeBtn("-1 s", () => { _host.SetNudge(h.Id, nudge.PreDeltaS, nudge.PostDeltaS - 1); _host.LoadFromLedger(); Refresh(); }));
        cutRow.Children.Add(MakeNudgeBtn("+1 s", () => { _host.SetNudge(h.Id, nudge.PreDeltaS, nudge.PostDeltaS + 1); _host.LoadFromLedger(); Refresh(); }));
        if (nudge.PreDeltaS != 0 || nudge.PostDeltaS != 0)
        {
            var undo = new Button { Content = "Undo changes", Classes = { "link" }, VerticalAlignment = VerticalAlignment.Center };
            undo.Click += (_, _) => { _host.SetNudge(h.Id, 0, 0); _host.LoadFromLedger(); Refresh(); };
            cutRow.Children.Add(undo);
        }
        panel.Children.Add(cutRow);

        // Kill list
        var killsPanel = new StackPanel { Spacing = 4 };
        killsPanel.Children.Add(new TextBlock { Text = "Kills", Classes = { "h3" }, Margin = new Thickness(0, 4, 0, 2) });
        for (var i = 0; i < h.Kills.Count; i++)
        {
            var k = h.Kills[i];
            var when = i == 0 ? "First" : $"+{k.GapS:0.0} s";
            var tags = k.Tags.Count > 0 ? string.Join(", ", k.Tags) : "";
            killsPanel.Children.Add(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("64,120,*,Auto"),
                Children =
                {
                    new TextBlock { Text = when, Classes = { "meta" }, FontSize = 12.5 },
                    new TextBlock { Text = DemoAnalyzer.PrettyWeapon(k.Weapon), FontWeight = FontWeight.SemiBold, FontSize = 13, [ColumnProperty] = 1 },
                    new TextBlock { Text = k.Victim, FontSize = 13, [ColumnProperty] = 2 },
                    new TextBlock { Text = tags, Classes = { "meta" }, FontSize = 12, [ColumnProperty] = 3 },
                }
            });
        }
        panel.Children.Add(killsPanel);

        // Vault compress link
        if (!string.IsNullOrEmpty(m.DemPath) && string.IsNullOrEmpty(m.VaultPath))
        {
            var compress = new Button { Content = "Compress this demo to save space", Classes = { "link" }, HorizontalAlignment = HorizontalAlignment.Left };
            compress.Click += async (_, _) =>
            {
                compress.IsEnabled = false;
                _onStatus($"Compressing {m.MapDisplay}...");
                try
                {
                    await _host.CompressDemoAsync(m.MatchId, m.DemPath, m.NetworkProtocol ?? 0);
                    _host.LoadFromLedger();
                    _onStatus($"Compressed {m.MapDisplay}.");
                    Refresh();
                }
                catch (Exception ex)
                {
                    _onStatus($"Could not compress: {ex.Message}");
                    compress.IsEnabled = true;
                }
            };
            panel.Children.Add(compress);
        }

        return panel;
    }

    private Control BuildBestRoundsPage()
    {
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 14 };
        page.Children.Add(new TextBlock { Text = "Best rounds of all matches", Classes = { "h1" } });

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var minBox = new ComboBox { MinWidth = 110, ItemsSource = new[] { "1+ kills", "2+ kills", "3+ kills", "4+ kills", "Aces only" }, SelectedIndex = _bestMinKills - 1 };
        minBox.SelectionChanged += (_, _) => { _bestMinKills = minBox.SelectedIndex + 1; Refresh(); };
        var filterBox = new ComboBox { MinWidth = 140, ItemsSource = new[] { "All rounds", "Clutches", "Special kills" }, SelectedIndex = _bestFilter switch { "clutch" => 1, "special" => 2, _ => 0 } };
        filterBox.SelectionChanged += (_, _) => { _bestFilter = filterBox.SelectedIndex switch { 1 => "clutch", 2 => "special", _ => "all" }; Refresh(); };
        var sortBox = new ComboBox { MinWidth = 130, ItemsSource = new[] { "Best first", "Newest first", "Most kills" }, SelectedIndex = _bestSort switch { "recent" => 1, "kills" => 2, _ => 0 } };
        sortBox.SelectionChanged += (_, _) => { _bestSort = sortBox.SelectedIndex switch { 1 => "recent", 2 => "kills", _ => "score" }; Refresh(); };
        var searchBox = new TextBox { Watermark = "Map, weapon or player", MinWidth = 220, Text = _bestSearch };
        searchBox.TextChanged += (_, _) => { _bestSearch = searchBox.Text ?? ""; Refresh(); };
        toolbar.Children.Add(minBox);
        toolbar.Children.Add(filterBox);
        toolbar.Children.Add(sortBox);
        toolbar.Children.Add(searchBox);
        page.Children.Add(toolbar);

        var q = _host.Matches.SelectMany(m => m.Highlights.Select(h => (Match: m, H: h)))
            .Where(x => x.H.KillsCount >= _bestMinKills);
        if (_bestFilter == "clutch")
            q = q.Where(x => x.H.Tags.Any(t => t.Contains("clutch", StringComparison.OrdinalIgnoreCase)));
        else if (_bestFilter == "special")
            q = q.Where(x => x.H.Tags.Any(t => t is "smoke" or "wallbang" or "blind" or "noscope"));
        if (!string.IsNullOrWhiteSpace(_bestSearch))
        {
            var s = _bestSearch.Trim();
            q = q.Where(x => x.Match.MapDisplay.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                             x.H.PlayerName.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                             x.H.Weapons.Any(w => w.Contains(s, StringComparison.OrdinalIgnoreCase)));
        }

        var rows = _bestSort switch
        {
            "recent" => q.OrderByDescending(x => x.Match.MtimeUnix).ToList(),
            "kills" => q.OrderByDescending(x => x.H.KillsCount).ThenByDescending(x => x.H.Score).ToList(),
            _ => q.OrderByDescending(x => x.H.Score).ToList(),
        };

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        tools.Children.Add(new TextBlock { Text = $"{rows.Count} {(rows.Count == 1 ? "round" : "rounds")}", Classes = { "meta" }, VerticalAlignment = VerticalAlignment.Center });
        var selTop = new Button { Content = "Select best 5", Classes = { "link" } };
        selTop.Click += (_, _) =>
        {
            foreach (var r in rows.Take(5)) _selectedHighlights.Add(r.H.Id);
            _onSelectionChanged();
            Refresh();
        };
        var clearSel = new Button { Content = "Clear selection", Classes = { "link" } };
        clearSel.Click += (_, _) =>
        {
            _selectedHighlights.Clear();
            _onSelectionChanged();
            Refresh();
        };
        tools.Children.Add(selTop);
        tools.Children.Add(clearSel);
        page.Children.Add(tools);

        if (rows.Count == 0)
        {
            page.Children.Add(new TextBlock { Text = "No rounds match those filters.", Classes = { "meta" } });
            return page;
        }

        var table = new StackPanel { Spacing = 0 };
        table.Children.Add(new Border
        {
            [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 6),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("34,190,64,140,*,70,Auto"),
                Children =
                {
                    new TextBlock { Text = "", Classes = { "meta" } },
                    new TextBlock { Text = "Match", Classes = { "meta" }, FontWeight = FontWeight.SemiBold, [ColumnProperty] = 1 },
                    new TextBlock { Text = "Kills", Classes = { "meta" }, FontWeight = FontWeight.SemiBold, [ColumnProperty] = 2 },
                    new TextBlock { Text = "Player", Classes = { "meta" }, FontWeight = FontWeight.SemiBold, [ColumnProperty] = 3 },
                    new TextBlock { Text = "Weapons", Classes = { "meta" }, FontWeight = FontWeight.SemiBold, [ColumnProperty] = 4 },
                    new TextBlock { Text = "Length", Classes = { "meta" }, FontWeight = FontWeight.SemiBold, [ColumnProperty] = 5 },
                    new TextBlock { Text = "", [ColumnProperty] = 6 },
                }
            }
        });

        foreach (var (m, h) in rows.Take(100))
        {
            var chk = new CheckBox { IsChecked = _selectedHighlights.Contains(h.Id), VerticalAlignment = VerticalAlignment.Center };
            chk.IsCheckedChanged += (_, _) =>
            {
                if (chk.IsChecked == true) _selectedHighlights.Add(h.Id);
                else _selectedHighlights.Remove(h.Id);
                _onSelectionChanged();
            };

            var openBtn = new Button { Content = "Open", Classes = { "link" } };
            openBtn.Click += (_, _) =>
            {
                _showBest = false;
                _openMatchId = m.MatchId;
                _openRound = h.Round;
                Refresh();
            };

            table.Children.Add(new Border
            {
                [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(8, 7),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("34,190,64,140,*,70,Auto"),
                    Children =
                    {
                        chk,
                        new TextBlock { Text = $"{m.MapDisplay}, R{h.Round}", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, [ColumnProperty] = 1 },
                        new TextBlock { Text = h.KillsCount >= 5 ? "Ace" : $"{h.KillsCount}K", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center, [ColumnProperty] = 2 },
                        new TextBlock { Text = h.PlayerName, Classes = { "meta" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, [ColumnProperty] = 3 },
                        new TextBlock { Text = string.Join(", ", h.Weapons.Select(DemoAnalyzer.PrettyWeapon)), Classes = { "meta" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, [ColumnProperty] = 4 },
                        new TextBlock { Text = $"{Math.Round(h.EstDurationS)} s", Classes = { "meta" }, VerticalAlignment = VerticalAlignment.Center, [ColumnProperty] = 5 },
                        openBtn,
                    }
                }
            });
        }
        page.Children.Add(table);
        return page;
    }

    private Button MakeNudgeBtn(string label, Action onClick)
    {
        var b = new Button { Content = label, Classes = { "btn", "btn-sm" }, Padding = new Thickness(8, 3) };
        b.Click += (_, _) => onClick();
        return b;
    }

    private List<HighlightItem> StarsOf(MatchView m) =>
        m.Highlights.Where(h => h.KillsCount >= _host.Settings.MinKills).OrderBy(h => h.Round).ToList();

    private static HighlightItem? HighlightOf(MatchView m, int round) =>
        m.Highlights.Where(h => h.Round == round).OrderByDescending(h => h.KillsCount).FirstOrDefault();

    private int? PickBestRound(MatchView? m)
    {
        if (m == null) return null;
        return StarsOf(m).OrderByDescending(h => h.Score).FirstOrDefault()?.Round
            ?? m.Highlights.OrderByDescending(h => h.Score).FirstOrDefault()?.Round;
    }

    private static (int Us, int Them)? ComputeScore(MatchView m)
    {
        var known = m.Rounds.Where(r => r.Won.HasValue).ToList();
        if (known.Count == 0) return null;
        var us = known.Count(r => r.Won == true);
        return (us, known.Count - us);
    }

    private static string FormatDay(long unix)
    {
        if (unix <= 0) return "Earlier";
        var dt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().Date;
        var today = DateTime.Today;
        var days = (today - dt).Days;
        if (days == 0) return "Today";
        if (days == 1) return "Yesterday";
        if (days > 1 && days < 7) return dt.ToString("dddd");
        return dt.ToString("dd MMM yyyy");
    }

    private static string FormatTime(long unix)
    {
        if (unix <= 0) return "";
        return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("HH:mm");
    }

    private static Control MakeMapThumb(string mapName, double width, double height)
    {
        try
        {
            var uri = new Uri(LookPalette.MapAssetUri(mapName));
            if (AssetLoader.Exists(uri))
            {
                using var stream = AssetLoader.Open(uri);
                var bmp = new Bitmap(stream);
                var img = new Image { Source = bmp, Stretch = Stretch.UniformToFill, Height = height };
                if (!double.IsNaN(width)) img.Width = width;
                return img;
            }
        }
        catch { }
        var fallback = new Border
        {
            [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgWell"),
            Height = height,
        };
        if (!double.IsNaN(width)) fallback.Width = width;
        return fallback;
    }
}
