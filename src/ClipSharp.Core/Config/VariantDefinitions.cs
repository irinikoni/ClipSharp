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
        new("live", "Live", "What you saw live, at max settings (120→600→60 FPS).", false),
        new("xray", "X-Ray", "Outlines through walls, good for smokes and wallbangs (60→600→60 FPS).", false),
        new("lowflash_xray", "LowFlash", "Flashes at 30% with X-Ray, so you can see blind kills.", false),
        new("fragmovie", "Frag", "Killfeed only, no radar, stronger colors and 75% motion blur.", false),
        new("cinematic", "Cine", "No HUD and no radar.", false),
        new("slowmo", "0.5x", "Half speed at 60 FPS, made from the same recording.", true),
        new("review", "Review", "Quick review clip, no blur, at your current resolution. About 10s, or 25s the first time.", false),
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
