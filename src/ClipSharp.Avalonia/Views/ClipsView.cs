using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ClipSharp.Avalonia.Views;

/// <summary>
/// Port of ClipSharp's Clips page: searchable clip list, OS playback, lossless FFmpeg trim,
/// 20/50 MB Discord copies, and webhook upload.
/// </summary>
public sealed class ClipsView : Grid
{
    private readonly LinuxClipSharpHost _host;
    private readonly Action<string> _onStatus;
    private readonly TextBox _searchBox = new() { Watermark = "Search clips" };
    private readonly StackPanel _listPanel = new() { Spacing = 0 };
    private readonly ContentControl _detailHost = new();
    private string? _selectedPath;

    public ClipsView(LinuxClipSharpHost host, Action<string> onStatus)
    {
        _host = host;
        _onStatus = onStatus;

        ColumnDefinitions = new ColumnDefinitions("290,*");
        _searchBox.TextChanged += (_, _) => RenderList();

        var side = new Border
        {
            [!Border.BackgroundProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgTop"),
            [!Border.BorderBrushProperty] = new global::Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Line"),
            BorderThickness = new Thickness(0, 0, 1, 0),
        };
        var sideGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var openFolder = new Button { Content = "Open folder", Classes = { "btn", "btn-sm" } };
        openFolder.Click += (_, _) =>
        {
            var dir = _host.Settings.OutputDir;
            Directory.CreateDirectory(dir);
            LinuxClipSharpHost.OpenWithOs(dir);
        };
        sideGrid.Children.Add(new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 8,
            Children = { _searchBox, openFolder }
        });
        var scroller = new ScrollViewer { Content = _listPanel };
        SetRow(scroller, 1);
        sideGrid.Children.Add(scroller);
        side.Child = sideGrid;
        Children.Add(side);

        var detailScroller = new ScrollViewer { Content = _detailHost };
        SetColumn(detailScroller, 1);
        Children.Add(detailScroller);
    }

    public void Refresh()
    {
        _host.RefreshClips();
        if (_selectedPath != null && _host.Clips.All(c => c.FullPath != _selectedPath))
            _selectedPath = null;
        if (_selectedPath == null && _host.Clips.Count > 0)
            _selectedPath = _host.Clips[0].FullPath;

        RenderList();
        RenderDetail();
    }

    private void RenderList()
    {
        _listPanel.Children.Clear();
        var q = (_searchBox.Text ?? "").Trim();
        var clips = _host.Clips.Where(c => q.Length == 0 || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        if (clips.Count == 0)
        {
            _listPanel.Children.Add(new TextBlock
            {
                Text = "No clips found.",
                Classes = { "meta" },
                Margin = new Thickness(14, 16),
            });
            return;
        }

        foreach (var c in clips)
        {
            var row = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = c.Name, FontSize = 13, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = $"{c.SizeBytes / 1048576.0:0.0} MB, {c.LastWriteTime:yyyy-MM-dd HH:mm}", Classes = { "meta" }, FontSize = 12 },
                }
            };
            var btn = new Button { Content = row, Classes = { "rail-item" } };
            btn.Classes.Set("active", c.FullPath == _selectedPath);
            btn.Click += (_, _) => { _selectedPath = c.FullPath; RenderList(); RenderDetail(); };
            _listPanel.Children.Add(btn);
        }
    }

    private void RenderDetail()
    {
        var clip = _host.Clips.FirstOrDefault(c => c.FullPath == _selectedPath);
        if (clip == null)
        {
            _detailHost.Content = new StackPanel
            {
                Margin = new Thickness(32, 40),
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = "No clip selected", Classes = { "h2" } },
                    new TextBlock { Text = "Pick one on the left to play, trim or share it.", Classes = { "meta" } },
                }
            };
            return;
        }

        var page = new StackPanel { Margin = new Thickness(28, 22, 28, 36), Spacing = 20, MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };

        page.Children.Add(new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = clip.Name, Classes = { "h1" }, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = $"{clip.SizeBytes / 1048576.0:0.0} MB, saved {clip.LastWriteTime:yyyy-MM-dd HH:mm}", Classes = { "meta" } },
            }
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var playBtn = new Button { Content = "Play clip", Classes = { "btn-primary" } };
        playBtn.Click += (_, _) => LinuxClipSharpHost.OpenWithOs(clip.FullPath);
        var revealBtn = new Button { Content = "Show in folder", Classes = { "btn" } };
        revealBtn.Click += (_, _) => LinuxClipSharpHost.RevealInFolder(clip.FullPath);
        var copyPathBtn = new Button { Content = "Copy path", Classes = { "btn" } };
        copyPathBtn.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.Clipboard != null)
            {
                await top.Clipboard.SetTextAsync(clip.FullPath);
                _onStatus("Copied clip path.");
            }
        };
        var sendBtn = new Button { Content = "Send to Discord", Classes = { "btn" } };
        sendBtn.Click += async (_, _) =>
        {
            sendBtn.IsEnabled = false;
            _onStatus($"Sending {clip.Name} to Discord...");
            try
            {
                await _host.SendClipToDiscordAsync(clip.FullPath);
                _onStatus($"Sent {clip.Name} to Discord.");
            }
            catch (Exception ex) { _onStatus($"Discord upload failed: {ex.Message}"); }
            finally { sendBtn.IsEnabled = true; }
        };
        var delBtn = new Button { Content = "Delete", Classes = { "btn-danger" } };
        delBtn.Click += (_, _) =>
        {
            try { _host.DeleteClip(clip.FullPath); _onStatus($"Deleted {clip.Name}."); Refresh(); }
            catch (Exception ex) { _onStatus($"Could not delete: {ex.Message}"); }
        };
        actions.Children.Add(playBtn);
        actions.Children.Add(revealBtn);
        actions.Children.Add(copyPathBtn);
        actions.Children.Add(sendBtn);
        actions.Children.Add(delBtn);
        page.Children.Add(actions);

        // Trim section
        var startBox = new TextBox { Watermark = "0", Width = 90, Text = "0" };
        var endBox = new TextBox { Watermark = "10", Width = 90, Text = "10" };
        var trimBtn = new Button { Content = "Save trimmed copy", Classes = { "btn", "btn-sm" } };
        trimBtn.Click += async (_, _) =>
        {
            if (!double.TryParse(startBox.Text, out var s) || !double.TryParse(endBox.Text, out var e) || e <= s)
            {
                _onStatus("Enter valid start and end seconds.");
                return;
            }
            trimBtn.IsEnabled = false;
            _onStatus("Saving trimmed copy...");
            try
            {
                var outPath = await _host.TrimClipAsync(clip.FullPath, s, e);
                _onStatus($"Saved {Path.GetFileName(outPath)}.");
                Refresh();
            }
            catch (Exception ex) { _onStatus($"Trim failed: {ex.Message}"); }
            finally { trimBtn.IsEnabled = true; }
        };

        page.Children.Add(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Trim", Classes = { "h2" } },
                new TextBlock { Text = "Creates a lossless copy between the start and end times using FFmpeg.", Classes = { "meta" } },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = "Start (s)", VerticalAlignment = VerticalAlignment.Center },
                        startBox,
                        new TextBlock { Text = "End (s)", VerticalAlignment = VerticalAlignment.Center },
                        endBox,
                        trimBtn,
                    }
                }
            }
        });

        // Sharing / Discord smaller copies
        var copy20 = new Button { Content = "Make 20 MB copy", Classes = { "btn", "btn-sm" } };
        copy20.Click += async (_, _) => await MakeDiscordCopy(clip.FullPath, 20, copy20);
        var copy50 = new Button { Content = "Make 50 MB copy", Classes = { "btn", "btn-sm" } };
        copy50.Click += async (_, _) => await MakeDiscordCopy(clip.FullPath, 50, copy50);

        page.Children.Add(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Sharing", Classes = { "h2" } },
                new TextBlock { Text = "Discord allows 20 MB for free accounts, 50 MB with Nitro Basic.", Classes = { "meta" } },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { copy20, copy50 } },
            }
        });

        _detailHost.Content = page;
    }

    private async Task MakeDiscordCopy(string fullPath, double mb, Button btn)
    {
        btn.IsEnabled = false;
        _onStatus($"Making {mb:0} MB copy...");
        try
        {
            var outPath = await _host.CreateDiscordCopyAsync(fullPath, mb);
            _onStatus($"Saved {Path.GetFileName(outPath)}.");
            Refresh();
        }
        catch (Exception ex) { _onStatus($"Could not compress clip: {ex.Message}"); }
        finally { btn.IsEnabled = true; }
    }
}
