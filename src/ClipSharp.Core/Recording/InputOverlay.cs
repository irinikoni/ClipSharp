using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipSharp.Core.Config;
using DemoFile;
using DemoFile.Game.Cs;

namespace ClipSharp.Core.Recording;

[Flags]
public enum InputKeys
{
    None = 0, W = 1, A = 2, S = 4, D = 8, Walk = 16, Duck = 32, Jump = 64, Attack = 128, Attack2 = 256,
}

public readonly record struct InputSample(int Tick, InputKeys Keys);

/// <summary>A stretch of the clip: the demo tick on its first frame and how long it plays.</summary>
public readonly record struct ClipSpan(double FirstTick, double Seconds);

public readonly record struct InputChange(
    [property: JsonPropertyName("t")] double Time,
    [property: JsonPropertyName("k")] int Keys);

/// <summary>Keys held over a clip, stored next to it as <c>name.keys.json</c>.</summary>
public sealed record InputTrack(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("changes")] List<InputChange> Changes)
{
    public const int CurrentVersion = 1;

    public static string PathFor(string clipPath) => Path.ChangeExtension(clipPath, ".keys.json");

    public void Save(string clipPath) =>
        File.WriteAllText(PathFor(clipPath), JsonSerializer.Serialize(this, CoreJsonContext.Default.InputTrack));

    public static InputTrack? Load(string clipPath)
    {
        try
        {
            var path = PathFor(clipPath);
            if (!File.Exists(path)) return null;
            var track = JsonSerializer.Deserialize(File.ReadAllText(path), CoreJsonContext.Default.InputTrack);
            return track is { Version: CurrentVersion, Changes: not null } ? track : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The keys of the part between two times, re-timed to start at zero.</summary>
    public InputTrack Slice(double start, double end)
    {
        var result = new List<InputChange>();
        var held = 0;
        foreach (var c in Changes)
        {
            if (c.Time <= start) held = c.Keys;
            else break;
        }
        if (held != 0) result.Add(new(0, held));
        foreach (var c in Changes)
            if (c.Time > start && c.Time < end)
                result.Add(new(Math.Round(c.Time - start, 3), c.Keys));
        return new(Version, result);
    }
}

public static class InputTrackBuilder
{
    /// <summary>A shorter tap is hard to see at 60 FPS, so a key stays lit at least this long.</summary>
    private const double MinLitSeconds = 0.1;

    public static InputTrack Build(
        IReadOnlyList<InputSample> samples, IReadOnlyList<ClipSpan> spans, double tickRate, double slowdown)
    {
        var rate = tickRate > 0 ? tickRate : 64.0;
        var timeline = new List<(double Time, int Keys)>();
        double offset = 0;
        foreach (var span in spans)
        {
            var end = span.FirstTick + span.Seconds * rate;
            var held = InputKeys.None;
            foreach (var s in samples)
                if (s.Tick <= span.FirstTick) held = s.Keys;
            timeline.Add((offset * slowdown, (int)held));
            foreach (var s in samples)
                if (s.Tick > span.FirstTick && s.Tick < end)
                    timeline.Add(((offset + (s.Tick - span.FirstTick) / rate) * slowdown, (int)s.Keys));
            offset += span.Seconds;
        }

        // Light intervals per key, short ones stretched to the minimum, then merged back into changes.
        var total = offset * slowdown;
        var edges = new SortedDictionary<double, (int On, int Off)>();
        foreach (InputKeys key in Enum.GetValues<InputKeys>())
        {
            if (key == InputKeys.None) continue;
            var intervals = new List<(double From, double To)>();
            double? from = null;
            foreach (var (time, keys) in timeline)
            {
                var down = (keys & (int)key) != 0;
                if (down) from ??= time;
                else if (from is { } f) { intervals.Add((f, Math.Max(time, f + MinLitSeconds))); from = null; }
            }
            if (from is { } open) intervals.Add((open, total));

            for (var i = 0; i < intervals.Count; i++)
            {
                var (a, b) = intervals[i];
                while (i + 1 < intervals.Count && intervals[i + 1].From <= b) b = Math.Max(b, intervals[++i].To);
                Edge(a, (int)key, 0);
                if (b < total) Edge(b, 0, (int)key);
            }
        }

        var changes = new List<InputChange>();
        var state = 0;
        foreach (var (time, edge) in edges)
        {
            var next = (state & ~edge.Off) | edge.On;
            if (next != state) changes.Add(new(time, next));
            state = next;
        }
        return new(InputTrack.CurrentVersion, changes);

        void Edge(double time, int on, int off)
        {
            var t = Math.Round(time, 3);
            edges.TryGetValue(t, out var e);
            edges[t] = (e.On | on, e.Off | off);
        }
    }
}

/// <summary>Draws the keys as an ASS subtitle, for burning into a shared copy of a clip.</summary>
public static class InputOverlayAss
{
    private const int Left = 36, Top = 820;
    private const string Plate = @"\bord1.5\shad0\1c&H140E0B&\1a&H61&\3c&HFFFFFF&\3a&HCC&";
    private const string Lit = @"\bord0\shad0\1c&H0B9EF5&\1a&H00&";

    private sealed record Key(InputKeys Id, int X, int Y, string Shape, string Label, int CenterX, int CenterY, int Size);

    private static readonly Key[] Board =
    [
        Cap(InputKeys.W, 126, 8, 44, 44, "W", 25),
        Cap(InputKeys.Walk, 8, 58, 58, 44, "Shift", 18),
        Cap(InputKeys.A, 72, 58, 44, 44, "A", 25),
        Cap(InputKeys.S, 121, 58, 44, 44, "S", 25),
        Cap(InputKeys.D, 170, 58, 44, 44, "D", 25),
        Cap(InputKeys.Duck, 8, 108, 58, 40, "Ctrl", 18),
        Cap(InputKeys.Jump, 72, 108, 191, 40, "Space", 18),
        new(InputKeys.Attack, 280, 8, "m 35 0 b 12 0 0 18 0 44 l 0 60 35 60", "", 0, 0, 0),
        new(InputKeys.Attack2, 319, 8, "m 0 0 b 23 0 35 18 35 44 l 35 60 0 60", "", 0, 0, 0),
    ];

    private static Key Cap(InputKeys id, int x, int y, int w, int h, string label, int size) =>
        new(id, x, y, Rounded(w, h, 7), label, x + w / 2, y + h / 2, size);

    private static string Rounded(int w, int h, int r) =>
        $"m {r} 0 l {w - r} 0 b {w} 0 {w} 0 {w} {r} l {w} {h - r} b {w} {h} {w} {h} {w - r} {h} " +
        $"l {r} {h} b 0 {h} 0 {h} 0 {h - r} l 0 {r} b 0 0 0 0 {r} 0";

    public static string Build(InputTrack track, double clipSeconds)
    {
        var sb = new StringBuilder();
        sb.Append("[Script Info]\nScriptType: v4.00+\nPlayResX: 1920\nPlayResY: 1080\n\n");
        sb.Append("[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, OutlineColour, BackColour, Bold, BorderStyle, Outline, Shadow, Alignment, Encoding\n");
        sb.Append("Style: K,Bahnschrift,24,&H00F6F4F3,&H00000000,&H00000000,-1,1,0,0,7,1\n\n");
        sb.Append("[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");

        foreach (var key in Board)
        {
            Shape(0, 0, clipSeconds, Plate, key);
            Label(0, 0, clipSeconds, "&HF6F4F3&", key);
        }
        // Mouse body and wheel.
        Line(0, 0, clipSeconds, $@"{{\an7\pos({Left + 280},{Top + 72}){Plate}\p1}}m 0 0 l 74 0 74 38 b 74 63 59 76 37 76 b 15 76 0 63 0 38");
        Line(0, 0, clipSeconds, $@"{{\an7\pos({Left + 314},{Top + 24})\bord0\shad0\1c&HFFFFFF&\1a&H8C&\p1}}{Rounded(6, 22, 3)}");

        foreach (var key in Board)
        {
            double? from = null;
            foreach (var change in track.Changes.Append(new InputChange(clipSeconds, 0)))
            {
                var down = (change.Keys & (int)key.Id) != 0;
                if (down) from ??= change.Time;
                else if (from is { } f)
                {
                    var to = Math.Min(change.Time, clipSeconds);
                    Shape(1, f, to, Lit, key);
                    Label(2, f, to, "&H0A1014&", key);
                    from = null;
                }
            }
        }
        return sb.ToString();

        void Shape(int layer, double start, double end, string style, Key key) =>
            Line(layer, start, end, $@"{{\an7\pos({Left + key.X},{Top + key.Y}){style}\p1}}{key.Shape}");

        void Label(int layer, double start, double end, string colour, Key key)
        {
            if (key.Label.Length == 0) return;
            Line(layer, start, end, $@"{{\an5\pos({Left + key.CenterX},{Top + key.CenterY})\fs{key.Size}\bord0\shad0\1c{colour}}}{key.Label}");
        }

        void Line(int layer, double start, double end, string text) =>
            sb.Append("Dialogue: ").Append(layer).Append(',').Append(Time(start)).Append(',').Append(Time(end))
              .Append(",K,,0,0,0,,").Append(text).Append('\n');
    }

    private static string Time(double seconds)
    {
        var cs = (long)Math.Round(Math.Max(0, seconds) * 100);
        return string.Create(CultureInfo.InvariantCulture, $"{cs / 360000}:{cs / 6000 % 60:00}:{cs / 100 % 60:00}.{cs % 100:00}");
    }
}

/// <summary>Makes the copy that is shared when the keys are switched on. The clip itself is never changed.</summary>
public static class InputOverlayShare
{
    public static async Task<string> SourceAsync(
        string? ffmpeg, string clipPath, bool showKeys, CancellationToken ct = default)
    {
        if (!showKeys || InputTrack.Load(clipPath) is not { } track) return clipPath;
        if (ffmpeg is null) throw new InvalidOperationException("FFmpeg isn't installed. Add it from Setup.");

        var dir = Path.GetDirectoryName(Path.GetFullPath(clipPath))!;
        var target = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(clipPath)}_keys.mp4");
        var newest = new[] { File.GetLastWriteTimeUtc(clipPath), File.GetLastWriteTimeUtc(InputTrack.PathFor(clipPath)) }.Max();
        if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= newest) return target;

        var (duration, _) = await DiscordCompressor.ProbeDurationAndFpsAsync(ffmpeg, clipPath, ct);
        var work = Directory.CreateTempSubdirectory("clipsharp_keys_").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(work, "keys.ass"), InputOverlayAss.Build(track, duration ?? 0), ct);
            var psi = new ProcessStartInfo(ffmpeg)
            {
                // The filter takes a bare file name, so no path needs escaping.
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            foreach (var arg in new[] { "-y", "-v", "error", "-i", Path.GetFullPath(clipPath), "-vf", "ass=keys.ass",
                         "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
                         "-c:a", "copy", "-movflags", "+faststart", "out.mp4" })
                psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi)!;
            var errors = await process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new InvalidOperationException($"Couldn't draw the keys: {errors.Trim()}");
            File.Move(Path.Combine(work, "out.mp4"), target, overwrite: true);
            return target;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }
}

/// <summary>Reads one player's held keys from a demo. Rules: docs/cs2-demo-telemetry.md.</summary>
public static class InputTrackReader
{
    public static async Task<List<InputSample>> ReadAsync(
        string demoPath, ulong steamId, int fromTick, int toTick, CancellationToken ct = default)
    {
        var parser = new CsDemoParser();
        var byTick = new SortedDictionary<int, InputKeys>();
        parser.UserCmdEvents.UserCmd += c =>
        {
            if (c.Command.Base is not { ExecutionNotes: null } cmd) return;
            // Commands are numbered in server ticks; highlights are in demo ticks.
            var tick = (int)c.ServerTickExecuted.Value - ((int)parser.CurrentGameTick.Value - parser.CurrentDemoTick.Value);
            if (tick < fromTick || tick > toTick) return;
            if (c.GetController(parser)?.SteamID != steamId) return;

            var keys = Map(c.Buttons);
            foreach (var step in cmd.SubtickMoves)
                if (step.Pressed) keys |= Map((InputButtons)step.Button);
            byTick[tick] = byTick.GetValueOrDefault(tick) | keys;
        };

        await using var fs = File.OpenRead(demoPath);
        var reader = DemoFileReader.Create(parser, fs);
        await reader.StartReadingAsync(ct);
        while (parser.CurrentDemoTick.Value <= toTick + 64 && await reader.MoveNextAsync(ct)) { }
        return byTick.Select(p => new InputSample(p.Key, p.Value)).ToList();
    }

    private static InputKeys Map(InputButtons b)
    {
        var keys = InputKeys.None;
        if (b.HasFlag(InputButtons.Forward)) keys |= InputKeys.W;
        if (b.HasFlag(InputButtons.MoveLeft)) keys |= InputKeys.A;
        if (b.HasFlag(InputButtons.Back)) keys |= InputKeys.S;
        if (b.HasFlag(InputButtons.MoveRight)) keys |= InputKeys.D;
        if (b.HasFlag(InputButtons.Walk)) keys |= InputKeys.Walk;
        if (b.HasFlag(InputButtons.Duck)) keys |= InputKeys.Duck;
        if (b.HasFlag(InputButtons.Jump)) keys |= InputKeys.Jump;
        if (b.HasFlag(InputButtons.Attack)) keys |= InputKeys.Attack;
        if (b.HasFlag(InputButtons.AttackSecondary)) keys |= InputKeys.Attack2;
        return keys;
    }
}
