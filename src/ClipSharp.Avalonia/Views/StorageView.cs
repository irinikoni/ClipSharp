using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ClipSharp.Core.Archive;
using ClipSharp.Core.Demos;

namespace ClipSharp.Avalonia.Views;

/// <summary>
/// Port of ClipSharp's Storage page: disk space usage, duplicate file merge (ArchiveHealthService),
/// leftover cleanup, and lossless .dem.gz demo compression / restore.
/// </summary>
public sealed class StorageView : Grid
{
    private readonly LinuxClipSharpHost _host;
    private readonly Action<string> _onStatus;
    private readonly ContentControl _paneHost = new();
    private readonly Dictionary<string, Button> _navBtns = new();
    private string _section = "disk";
    private ArchiveHealthReport? _lastHealth;

    public StorageView(LinuxClipSharpHost host, Action<string> onStatus)
    {
        _host = host;
        _onStatus = onStatus;
        ColumnDefinitions = new ColumnDefinitions("210,*");

        var nav = new StackPanel
        {
            Margin = new Thickness(12, 22, 12, 12),
            Spacing = 2,
            Children =
            {
                MakeNav("disk", "Disk space"),
                MakeNav("demos", "Demos"),
                MakeNav("versions", "CS2 versions"),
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
            "demos" => BuildDemosPane(),
            "versions" => BuildVersionsPane(),
            _ => BuildDiskPane(),
        };
    }

    private Button MakeNav(string id, string label)
    {
        var btn = new Button { Content = label, Classes = { "side-btn" } };
        btn.Click += (_, _) => { _section = id; Refresh(); };
        _navBtns[id] = btn;
        return btn;
    }

    private Control BuildDiskPane()
    {
        var (poolBytes, demosBytes, freeBytes, totalBytes) = _host.GetDiskUsage();
        var used = poolBytes + demosBytes;
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 18, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        page.Children.Add(new TextBlock { Text = "Disk space", Classes = { "h1" } });

        page.Children.Add(new TextBlock
        {
            Text = $"Demos: {FormatBytes(demosBytes)}   Saved CS2 versions: {FormatBytes(poolBytes)}   Free on drive: {FormatBytes(freeBytes)} of {FormatBytes(totalBytes)}",
            Classes = { "meta" },
            FontSize = 14,
        });

        // Flat usage bar
        var barPct = totalBytes > 0 ? Math.Clamp((double)used / totalBytes, 0.01, 1.0) : 0.0;
        var barTrack = new Border
        {
            [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgTrack"),
            Height = 10,
            CornerRadius = new CornerRadius(2),
            Child = new Border
            {
                [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Accent"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = Math.Max(4, barPct * 520),
                CornerRadius = new CornerRadius(2),
            },
            Width = 520,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        page.Children.Add(barTrack);

        page.Children.Add(new Border { [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"), Height = 1 });

        var gcBtn = new Button { Content = "Remove leftovers", Classes = { "btn", "btn-sm" } };
        gcBtn.Click += (_, _) =>
        {
            try
            {
                var (deleted, reclaimed) = _host.RunPoolGc();
                _onStatus($"Removed {deleted} leftover files ({FormatBytes(reclaimed)} freed).");
                Refresh();
            }
            catch (Exception ex) { _onStatus($"Cleanup failed: {ex.Message}"); }
        };
        page.Children.Add(SettingRow("Remove leftover files", "Files no saved CS2 version uses anymore.", gcBtn));

        var scanBtn = new Button { Content = "Look for duplicates", Classes = { "btn", "btn-sm" } };
        scanBtn.Click += async (_, _) =>
        {
            scanBtn.IsEnabled = false;
            _onStatus("Checking archive for duplicate files...");
            try
            {
                _lastHealth = await _host.ScanHealthAsync();
                _onStatus($"Found {FormatBytes(_lastHealth.ReclaimableDuplicateBytes)} that can be shared.");
                Refresh();
            }
            catch (Exception ex) { _onStatus($"Check failed: {ex.Message}"); }
            finally { scanBtn.IsEnabled = true; }
        };
        var healthActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { scanBtn } };
        if (_lastHealth != null && _lastHealth.ReclaimableDuplicateBytes > 0)
        {
            var repairBtn = new Button { Content = "Merge duplicates", Classes = { "btn-primary", "btn-sm" } };
            repairBtn.Click += async (_, _) =>
            {
                repairBtn.IsEnabled = false;
                _onStatus("Merging duplicate files...");
                try
                {
                    var res = await _host.RepairHealthAsync();
                    _onStatus($"Merged duplicates ({FormatBytes(res.ReclaimedBytes)} freed).");
                    _lastHealth = null;
                    Refresh();
                }
                catch (Exception ex) { _onStatus($"Merge failed: {ex.Message}"); }
                finally { repairBtn.IsEnabled = true; }
            };
            healthActions.Children.Add(repairBtn);
        }
        page.Children.Add(SettingRow("Merge duplicate files", "Identical files in your saved CS2 versions can share one copy.", healthActions));

        if (_lastHealth != null)
        {
            page.Children.Add(new TextBlock
            {
                Text = $"All versions: {FormatBytes(_lastHealth.LogicalBytes)}   Used on disk: {FormatBytes(_lastHealth.UniqueBytes)}   Already shared: {FormatBytes(_lastHealth.HardlinkSavingsBytes)}   Can be freed: {FormatBytes(_lastHealth.ReclaimableDuplicateBytes)}",
                Classes = { "meta" },
            });
        }

        page.Children.Add(new Border { [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"), Height = 1 });

        var openArchiveBtn = new Button { Content = "Open archive folder", Classes = { "btn", "btn-sm" } };
        openArchiveBtn.Click += (_, _) =>
        {
            Directory.CreateDirectory(_host.Pool.ArchiveRoot);
            LinuxClipSharpHost.OpenWithOs(_host.Pool.ArchiveRoot);
        };
        page.Children.Add(SettingRow("Archive folder", _host.Pool.ArchiveRoot, openArchiveBtn, isPath: true));
        return page;
    }

    private Control BuildDemosPane()
    {
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 14, MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left };
        var vaulted = _host.Matches.Where(m => !string.IsNullOrEmpty(m.VaultPath)).ToList();
        var live = _host.Matches.Where(m => !string.IsNullOrEmpty(m.DemPath) && string.IsNullOrEmpty(m.VaultPath)).ToList();

        page.Children.Add(new TextBlock { Text = "Demos", Classes = { "h1" } });
        page.Children.Add(new TextBlock
        {
            Text = $"{live.Count} ready to read, {vaulted.Count} compressed to save space.",
            Classes = { "meta" },
        });

        if (_host.Matches.Count == 0)
        {
            page.Children.Add(new TextBlock { Text = "No demos stored yet.", Classes = { "meta" } });
            return page;
        }

        foreach (var m in _host.Matches.Take(80))
        {
            var isCompressed = !string.IsNullOrEmpty(m.VaultPath);
            Button actionBtn;
            if (isCompressed)
            {
                actionBtn = new Button { Content = "Restore", Classes = { "btn", "btn-sm" } };
                actionBtn.Click += async (_, _) =>
                {
                    actionBtn.IsEnabled = false;
                    _onStatus($"Restoring {m.MapDisplay}...");
                    try
                    {
                        await _host.RestoreDemoAsync(m.MatchId);
                        _host.LoadFromLedger();
                        _onStatus($"Restored {m.MapDisplay}.");
                        Refresh();
                    }
                    catch (Exception ex) { _onStatus($"Restore failed: {ex.Message}"); actionBtn.IsEnabled = true; }
                };
            }
            else if (!string.IsNullOrEmpty(m.DemPath))
            {
                actionBtn = new Button { Content = "Compress", Classes = { "btn", "btn-sm" } };
                actionBtn.Click += async (_, _) =>
                {
                    actionBtn.IsEnabled = false;
                    _onStatus($"Compressing {m.MapDisplay}...");
                    try
                    {
                        await _host.CompressDemoAsync(m.MatchId, m.DemPath, m.NetworkProtocol ?? 0);
                        _host.LoadFromLedger();
                        _onStatus($"Compressed {m.MapDisplay}.");
                        Refresh();
                    }
                    catch (Exception ex) { _onStatus($"Compress failed: {ex.Message}"); actionBtn.IsEnabled = true; }
                };
            }
            else
            {
                actionBtn = new Button { Content = "Missing", Classes = { "btn", "btn-sm" }, IsEnabled = false };
            }

            page.Children.Add(new Border
            {
                [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 9),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("180,*,Auto"),
                    Children =
                    {
                        new StackPanel
                        {
                            Spacing = 2,
                            Children =
                            {
                                new TextBlock { Text = m.MapDisplay, FontWeight = FontWeight.SemiBold },
                                new TextBlock { Text = m.MtimeStr, Classes = { "meta" }, FontSize = 12 },
                            }
                        },
                        new TextBlock
                        {
                            Text = isCompressed ? $"Compressed (.dem.gz), {Path.GetFileName(m.VaultPath)}" : "Ready on disk",
                            Classes = { "meta" },
                            VerticalAlignment = VerticalAlignment.Center,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            [ColumnProperty] = 1,
                        },
                        new Border { Child = actionBtn, VerticalAlignment = VerticalAlignment.Center, [ColumnProperty] = 2 },
                    }
                }
            });
        }
        return page;
    }

    private Control BuildVersionsPane()
    {
        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 14, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        page.Children.Add(new TextBlock { Text = "CS2 versions", Classes = { "h1" } });
        page.Children.Add(new TextBlock
        {
            Text = "A demo only plays in the CS2 version it was recorded on. Automated CS2 video capture and version downloading are Windows-only; on Linux you can still inspect and compress demos from any version.",
            Classes = { "meta" },
            TextWrapping = TextWrapping.Wrap,
        });
        page.Children.Add(new TextBlock
        {
            Text = $"Current CS2 folder: {_host.CsgoDir ?? "Not found"}",
            Classes = { "path" },
            TextWrapping = TextWrapping.Wrap,
        });
        return page;
    }

    private static Control SettingRow(string title, string desc, Control right, bool isPath = false) => new Border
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
                        new TextBlock { Text = desc, Classes = { isPath ? "path" : "meta" }, TextWrapping = TextWrapping.Wrap },
                    }
                },
                new Border { Child = right, VerticalAlignment = VerticalAlignment.Center, [ColumnProperty] = 1 },
            }
        }
    };

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1073741824) return $"{bytes / 1073741824.0:0.0} GB";
        if (bytes >= 1048576) return $"{bytes / 1048576.0:0.0} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0} KB";
        return $"{bytes} B";
    }
}
