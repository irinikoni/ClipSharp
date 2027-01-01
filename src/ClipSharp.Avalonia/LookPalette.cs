using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Media;
using ClipSharp.Core.Win32;

namespace ClipSharp.Avalonia;

public sealed record LookDef(string Id, string Name, string Text, string Bg, string Accent, bool Classic = false);

public sealed record CustomLook(
    [property: JsonPropertyName("bg")] string Bg = "#33291F",
    [property: JsonPropertyName("accent")] string Accent = "#DFC08C",
    [property: JsonPropertyName("classic")] bool Classic = false);

public sealed class LookState
{
    [JsonPropertyName("look")] public string Look { get; set; } = "library";
    [JsonPropertyName("custom")] public CustomLook? Custom { get; set; }
}

[JsonSerializable(typeof(LookState))]
internal sealed partial class LookJsonContext : JsonSerializerContext;

/// <summary>
/// Port of wwwroot/js/look.js and theme.css. Library follows the open map; Green is 2003 Steam;
/// every other colourway is derived from a background and an accent so text stays readable.
/// </summary>
public static class LookPalette
{
    public static readonly IReadOnlyList<LookDef> Looks =
    [
        new("library", "Library", "Follows the map you open", "#33291F", "#DFC08C"),
        new("green", "Green", "Steam as it was in 2003", "#4C5844", "#DCCB63", Classic: true),
        new("steam", "Steam blue", "The colours of Steam today", "#1B2838", "#66C0F4"),
        new("slate", "Slate", "Blue-grey and sand", "#2A343E", "#D9C29B"),
        new("graphite", "Graphite", "Only greys", "#2C2C2E", "#D6D6DA"),
        new("forest", "Forest", "Dark green and lime", "#22332A", "#C3CF98"),
        new("teal", "Teal", "Sea green and yellow", "#1D3738", "#E2C878"),
        new("wine", "Wine", "Dark red and rose", "#3A222C", "#EBAFBC"),
        new("custom", "Your own", "Pick your colours below", "#33291F", "#DFC08C"),
    ];

    private static readonly Dictionary<string, Dictionary<string, string>> MapThemes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["inferno"] = new()
        {
            ["BgPage"] = "#3A2927", ["BgTop"] = "#2D1F1E", ["BgRow"] = "#44322F", ["BgHover"] = "#4D3734",
            ["BgWell"] = "#1F1514", ["BgTrack"] = "#2D1F1E", ["BgBtn"] = "#674B47", ["BgBtnHover"] = "#785A55",
            ["BgField"] = "#281B1A", ["Line"] = "#533D39", ["Muted"] = "#D0B5AE", ["Accent"] = "#E5B29C",
            ["AccentHover"] = "#F0C8B6", ["OnAccent"] = "#2F130A", ["Link"] = "#E5B29C", ["Bad"] = "#FF9A94",
        },
        ["ancient"] = new()
        {
            ["BgPage"] = "#24332B", ["BgTop"] = "#1B2721", ["BgRow"] = "#2B3C33", ["BgHover"] = "#32463B",
            ["BgWell"] = "#131C17", ["BgTrack"] = "#1B2721", ["BgBtn"] = "#465F51", ["BgBtnHover"] = "#547161",
            ["BgField"] = "#18221D", ["Line"] = "#384D42", ["Muted"] = "#AEC2B4", ["Accent"] = "#C3CF98",
            ["AccentHover"] = "#D5DFB2", ["OnAccent"] = "#1C2608", ["Link"] = "#C3CF98",
        },
        ["nuke"] = new()
        {
            ["BgPage"] = "#1F3735", ["BgTop"] = "#172A29", ["BgRow"] = "#254240", ["BgHover"] = "#2B4B48",
            ["BgWell"] = "#101E1D", ["BgTrack"] = "#172A29", ["BgBtn"] = "#3C6460", ["BgBtnHover"] = "#497671",
            ["BgField"] = "#142524", ["Line"] = "#315350", ["Muted"] = "#A9C6C2", ["Accent"] = "#DDC878",
            ["AccentHover"] = "#EADA99", ["OnAccent"] = "#2B2300", ["Link"] = "#DDC878",
        },
        ["anubis"] = new()
        {
            ["BgPage"] = "#412E20", ["BgTop"] = "#342419", ["BgRow"] = "#4B3626", ["BgHover"] = "#553D2B",
            ["BgWell"] = "#241811", ["BgTrack"] = "#342419", ["BgBtn"] = "#70533D", ["BgBtnHover"] = "#82624A",
            ["BgField"] = "#2E2016", ["Line"] = "#5A4331", ["Muted"] = "#D6BDA8", ["Accent"] = "#A5CFC2",
            ["AccentHover"] = "#BFE0D6", ["OnAccent"] = "#0B2F28", ["Link"] = "#A5CFC2",
        },
        ["overpass"] = new()
        {
            ["BgPage"] = "#35312E", ["BgTop"] = "#292624", ["BgRow"] = "#3E3A36", ["BgHover"] = "#48433F",
            ["BgWell"] = "#1C1A18", ["BgTrack"] = "#292624", ["BgBtn"] = "#605A55", ["BgBtnHover"] = "#726B65",
            ["BgField"] = "#252220", ["Line"] = "#4B4642", ["Muted"] = "#C5BDB6", ["Accent"] = "#D8B7A6",
            ["AccentHover"] = "#E6CCBF", ["Link"] = "#D8B7A6",
        },
    };

    private static readonly Dictionary<string, string> DefaultLibrary = new()
    {
        ["BgPage"] = "#33291F", ["BgTop"] = "#281F17", ["BgRow"] = "#3C3125", ["BgHover"] = "#44372A",
        ["BgWell"] = "#1C1610", ["BgTrack"] = "#281F17", ["BgBtn"] = "#5C4B3A", ["BgBtnHover"] = "#6D5A47",
        ["BgField"] = "#241C15", ["Line"] = "#4A3C2E",
        ["Head"] = "#F4F1EA", ["Text"] = "#DEE1E2", ["Muted"] = "#C9B9A2",
        ["Accent"] = "#DFC08C", ["AccentHover"] = "#ECD3A8", ["OnAccent"] = "#2B2110", ["Link"] = "#DFC08C",
        ["Good"] = "#9CCB86", ["Warn"] = "#F0C267", ["Bad"] = "#FF9D8A",
        ["Ct"] = "#9CC7EA", ["T"] = "#E8C176",
        ["EdgeHi"] = "#7D6750", ["EdgeLo"] = "#1E1711", ["Pick"] = "#4E412B",
    };

    private static readonly Dictionary<string, string> GreenTheme = new()
    {
        ["BgPage"] = "#4C5844", ["BgTop"] = "#3E4637", ["BgRow"] = "#434E3C", ["BgHover"] = "#56634D",
        ["BgWell"] = "#2E3529", ["BgTrack"] = "#384132", ["BgBtn"] = "#4C5844", ["BgBtnHover"] = "#5A6751",
        ["BgField"] = "#384132", ["Line"] = "#282E22",
        ["Head"] = "#FFFFFF", ["Text"] = "#E4E8DF", ["Muted"] = "#C6CCBF",
        ["Accent"] = "#DCCB63", ["AccentHover"] = "#E8DA82", ["OnAccent"] = "#1F2418", ["Link"] = "#DCCB63",
        ["Good"] = "#B5DB8B", ["Warn"] = "#F2CA66", ["Bad"] = "#FFA599",
        ["Ct"] = "#A9CFE8", ["T"] = "#EAD07E",
        ["EdgeHi"] = "#889180", ["EdgeLo"] = "#282E22", ["Pick"] = "#5E5B32",
    };

    private static string StateFilePath => Path.Combine(SteamEnvironment.GetAppDataDir(create: false), "look.json");

    public static LookState LoadState()
    {
        try
        {
            if (File.Exists(StateFilePath))
            {
                var json = File.ReadAllText(StateFilePath);
                var state = JsonSerializer.Deserialize(json, LookJsonContext.Default.LookState);
                if (state != null && Looks.Any(l => l.Id == state.Look))
                    return state;
            }
        }
        catch { }
        return new LookState();
    }

    public static void SaveState(LookState state)
    {
        try
        {
            var dir = SteamEnvironment.GetAppDataDir(create: true);
            var tmp = Path.Combine(dir, "look.json.tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, LookJsonContext.Default.LookState));
            File.Move(tmp, Path.Combine(dir, "look.json"), overwrite: true);
        }
        catch { }
    }

    public static Dictionary<string, string> ResolveTokens(string lookId, string? mapName, CustomLook? custom)
    {
        var tokens = new Dictionary<string, string>(DefaultLibrary);
        var def = Looks.FirstOrDefault(l => l.Id == lookId) ?? Looks[0];

        if (def.Id == "green")
        {
            foreach (var kv in GreenTheme) tokens[kv.Key] = kv.Value;
        }
        else if (def.Id == "library")
        {
            var key = NormalizeMapKey(mapName);
            if (key != null && MapThemes.TryGetValue(key, out var mapTokens))
                foreach (var kv in mapTokens) tokens[kv.Key] = kv.Value;
        }
        else
        {
            var bg = def.Id == "custom" ? custom?.Bg ?? "#33291F" : def.Bg;
            var accent = def.Id == "custom" ? custom?.Accent ?? "#DFC08C" : def.Accent;
            foreach (var kv in BuildPalette(bg, accent)) tokens[kv.Key] = kv.Value;
        }

        return tokens;
    }

    public static bool IsClassic(string lookId, CustomLook? custom) =>
        lookId == "green" || (lookId == "custom" && (custom?.Classic ?? false));

    public static void ApplyTo(IResourceDictionary resources, string lookId, string? mapName, CustomLook? custom)
    {
        var tokens = ResolveTokens(lookId, mapName, custom);
        foreach (var (key, hex) in tokens)
        {
            if (Color.TryParse(hex, out var color))
                resources[key] = new SolidColorBrush(color);
        }
    }

    public static string? NormalizeMapKey(string? map)
    {
        if (string.IsNullOrWhiteSpace(map)) return null;
        var s = map.Trim().ToLowerInvariant();
        if (s.StartsWith("de_", StringComparison.Ordinal)) s = s[3..];
        else if (s.StartsWith("cs_", StringComparison.Ordinal)) s = s[3..];
        return s;
    }

    public static string MapAssetUri(string? map)
    {
        var raw = (map ?? "").Trim().ToLowerInvariant();
        var file = raw.StartsWith("de_", StringComparison.Ordinal) || raw.StartsWith("cs_", StringComparison.Ordinal)
            ? raw
            : $"de_{raw}";
        return $"avares://ClipSharp/Assets/maps/{file}.webp";
    }

    public static Dictionary<string, string> BuildPalette(string bgHex, string accentHex)
    {
        if (!TryParseHex(bgHex, out var br, out var bg, out var bb))
            TryParseHex("#33291F", out br, out bg, out bb);
        if (!TryParseHex(accentHex, out var ar, out var ag, out var ab))
            TryParseHex("#DFC08C", out ar, out ag, out ab);

        var b = RgbToHsl(br, bg, bb);
        var a = RgbToHsl(ar, ag, ab);
        var h = b.H;
        var s = Math.Min(b.S, 0.55);
        string Shade(double light) => HslToHex(h, s, Math.Clamp(light, 0.0, 1.0));

        var l = Math.Clamp(b.L, 0.07, 0.26);
        while (Contrast(Shade(l + 0.135), "#F0F0F0") < 5.0 && l > 0.05) l -= 0.005;

        var hover = Shade(l + 0.066);
        var btn = Shade(l + 0.135);
        var main = ReadableOn(hover, a.H, a.S, a.L, 4.5);
        var m = HexToHsl(main);

        return new Dictionary<string, string>
        {
            ["BgPage"] = Shade(l),
            ["BgTop"] = Shade(l * 0.78),
            ["BgRow"] = Shade(l + 0.035),
            ["BgHover"] = hover,
            ["BgWell"] = Shade(l * 0.55),
            ["BgTrack"] = Shade(l * 0.78),
            ["BgBtn"] = btn,
            ["BgBtnHover"] = Shade(l + 0.185),
            ["BgField"] = Shade(l * 0.7),
            ["Line"] = Shade(l + 0.09),
            ["Head"] = ReadableOn(btn, h, Math.Min(s, 0.25), 0.96, 4.5),
            ["Text"] = ReadableOn(hover, h, Math.Min(s, 0.18), 0.88, 6.0),
            ["Muted"] = ReadableOn(hover, h, Math.Min(s, 0.24), 0.70, 4.5),
            ["Accent"] = main,
            ["AccentHover"] = HslToHex(m.H, m.S, Math.Min(1.0, m.L + 0.07)),
            ["OnAccent"] = HslToHex(m.H, Math.Min(m.S, 0.5), 0.08),
            ["Link"] = main,
            ["EdgeHi"] = Shade(l + 0.24),
            ["EdgeLo"] = Shade(l * 0.5),
            ["Pick"] = ComputePick(m),
        };
    }

    private static string ComputePick((double H, double S, double L) main)
    {
        var l = 0.29;
        var hex = HslToHex(main.H, Math.Min(main.S, 0.5), l);
        while (Contrast(hex, "#FFFFFF") < 4.6 && (l -= 0.01) > 0)
            hex = HslToHex(main.H, Math.Min(main.S, 0.5), l);
        return hex;
    }

    private static string ReadableOn(string backHex, double h, double s, double l, double least)
    {
        var hex = HslToHex(h, s, l);
        while (Contrast(hex, backHex) < least && l < 1.0)
        {
            l = Math.Min(1.0, l + 0.01);
            hex = HslToHex(h, s, l);
        }
        return hex;
    }

    private static bool TryParseHex(string hex, out double r, out double g, out double b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6) return false;
        try
        {
            r = Convert.ToByte(s[..2], 16) / 255.0;
            g = Convert.ToByte(s[2..4], 16) / 255.0;
            b = Convert.ToByte(s[4..6], 16) / 255.0;
            return true;
        }
        catch { return false; }
    }

    private static (double H, double S, double L) HexToHsl(string hex)
    {
        TryParseHex(hex, out var r, out var g, out var b);
        return RgbToHsl(r, g, b);
    }

    private static (double H, double S, double L) RgbToHsl(double r, double g, double b)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;
        var l = (max + min) / 2.0;
        if (d == 0) return (0, 0, l);
        var h = max == r ? ((g - b) / d + 6) % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60.0, d / (1.0 - Math.Abs(2.0 * l - 1.0)), l);
    }

    private static string HslToHex(double h, double s, double l)
    {
        var a = s * Math.Min(l, 1.0 - l);
        byte Part(double n)
        {
            var k = (n + h / 30.0) % 12.0;
            var v = l - a * Math.Max(-1.0, Math.Min(k - 3.0, Math.Min(9.0 - k, 1.0)));
            return (byte)Math.Clamp((int)Math.Round(v * 255.0), 0, 255);
        }
        return $"#{Part(0):X2}{Part(8):X2}{Part(4):X2}";
    }

    private static double Luminance(string hex)
    {
        TryParseHex(hex, out var r, out var g, out var b);
        static double Lin(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        return 0.2126 * Lin(r) + 0.7152 * Lin(g) + 0.0722 * Lin(b);
    }

    private static double Contrast(string a, string b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        var hi = Math.Max(la, lb);
        var lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }
}
