namespace ClipSharp.Core.Config;

public sealed record VariantDefinition(
    string Id,
    string Label,
    string Description,
    bool ReusesRawCapture);

public static class VariantDefinitions
{
    public static readonly IReadOnlyList<VariantDefinition> All =
    [
        new("live", "Live", "Live-accurate maxed preset (120→600→60 FPS).", false),
        new("xray", "X-Ray", "Player outlines through walls — great for smokes & wallbangs (60→600→60 FPS).", false),
        new("lowflash_xray", "LowFlash", "30% flashbang opacity + X-Ray so blind kills stay visible.", false),
        new("fragmovie", "Frag", "Killfeed-only HUD, no radar, vibrant grade, 75% Gaussian blur.", false),
        new("cinematic", "Cine", "Clean no-HUD look captured with HUD and radar disabled.", false),
        new("slowmo", "0.5x", "Half-speed 60 FPS slow-mo generated from raw capture (no extra CS2 launch).", true),
        new("review", "Review", "Quick review clip without blur, keeping current resolution (~25s cold · ~10s warm).", false),
    ];

    public static AppSettings ApplyVariantOverrides(AppSettings baseSettings, string variantId)
    {
        var s = baseSettings.Clone();
        switch (variantId)
        {
            case "xray":
                s.Xray = true;
                s.Fps = 60;
                break;
            case "lowflash_xray":
                s.Xray = true;
                s.FlashOpacity = 0.30;
                s.Fps = 60;
                break;
            case "fragmovie":
                s.Hud = "killfeed-only";
                s.Radar = "off";
                s.Blur = true;
                s.BlurAmount = 0.75;
                s.BlurWeighting = "gaussian";
                break;
            case "cinematic":
                s.Hud = "none";
                s.Radar = "off";
                break;
            case "slowmo":
                break;
            case "review":
                s.Blur = false;
                break;
        }
        return s;
    }

    public static string? BuildExtraFfmpegVideoFilter(string variantId) => variantId switch
    {
        "fragmovie" => "eq=contrast=1.08:saturation=1.18:brightness=0.01",
        "slowmo" => "setpts=2.0*PTS",
        _ => null,
    };

    public static string? BuildExtraFfmpegAudioFilter(string variantId) => variantId switch
    {
        "slowmo" => "atempo=0.5",
        _ => null,
    };
}
