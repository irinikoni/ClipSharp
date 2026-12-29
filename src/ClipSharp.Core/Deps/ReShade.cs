using System.IO.Compression;

namespace ClipSharp.Core.Deps;

/// <summary>
/// ReShade, loaded into the recording CS2 by HLAE. Everything lives in ClipSharp's own folder:
/// injected under the name dxgi.dll, ReShade reads its settings from the folder of that file,
/// so nothing is added to the game.
/// </summary>
public static class ReShade
{
    public sealed record Download(string Name, string Url, string Sha256);

    // Pinned: these run inside the game, so a changed file must not install.
    internal static readonly Download[] Downloads =
    [
        new("reshade.exe", "https://reshade.me/downloads/ReShade_Setup_6.9.1_Addon.exe",
            "bbc176d567b1c4f68b91f1362fb24f3f607104a494f431d99427c2d819551f5a"),
        new("addon.zip", "https://github.com/advancedfx/ReShade_advancedfx/releases/download/v1.4.1/ReShade_advancedfx_1_4_1.zip",
            "54cad3ae31d67164bf0d9c7c608c6291d10ffff949fe98dafb2afe1830ac29ad"),
        new("sweetfx.zip", "https://github.com/CeeJayDK/SweetFX/archive/93ddf39b357f5da534ed6d34ba4ec8cc7dcfa361.zip",
            "e1e1d6515d29c65fcf115c9692a1c5f91ffb8d9734e6871bcf67ac48588dbbce"),
        new("headers.zip", "https://github.com/crosire/reshade-shaders/archive/fd0022170615ce0d8162d219bff07232fa6dd84f.zip",
            "a3b110ba5118f3b944d74f0b0746c21280071d389ed98d615bf3c4b3a1778586"),
    ];

    public static string Dll(string dir) => Path.Combine(dir, "dxgi.dll");

    public static bool IsUsable(string dir) =>
        File.Exists(Dll(dir)) &&
        File.Exists(Path.Combine(dir, "ReShade_advancedfx.addon")) &&
        File.Exists(Path.Combine(dir, "shaders", "ReShade.fxh"));

    public static bool IsLook(string? look) => look is not null && Preset(look) is not null;

    /// <summary>Unpacks the four downloads. The ReShade installer is only read as a zip, never run.</summary>
    internal static void Unpack(string setupExe, string addonZip, string sweetFxZip, string headersZip, string target)
    {
        var shaders = Directory.CreateDirectory(Path.Combine(target, "shaders")).FullName;
        Extract(setupExe, e => e == "ReShade64.dll" ? Dll(target) : null);
        Extract(addonZip, e => e == "x64/ReShade_advancedfx.addon" ? Path.Combine(target, "ReShade_advancedfx.addon") : null);
        // Only file names are kept, so an entry cannot point outside the folder.
        Extract(sweetFxZip, e => IsShader(e) ? Path.Combine(shaders, Path.GetFileName(e)) : null);
        Extract(headersZip, e => IsShader(e) && e.EndsWith(".fxh", StringComparison.Ordinal)
            ? Path.Combine(shaders, Path.GetFileName(e)) : null);

        static bool IsShader(string entry) =>
            entry.Contains("/Shaders/", StringComparison.Ordinal) && !entry.EndsWith('/');

        static void Extract(string zipPath, Func<string, string?> destination)
        {
            using var zip = new ZipArchive(EmbeddedZip(File.ReadAllBytes(zipPath)), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
                if (destination(entry.FullName) is { } path)
                    entry.ExtractToFile(path, overwrite: true);
        }
    }

    /// <summary>
    /// The zip inside a file. The ReShade installer has a program before its zip and a signature
    /// after it, and ZipArchive accepts neither, so cut the zip out using its own end record.
    /// </summary>
    private static MemoryStream EmbeddedZip(byte[] file)
    {
        var end = file.AsSpan().LastIndexOf("PK\u0005\u0006"u8);
        if (end < 0 || end + 22 > file.Length) throw new InvalidDataException("No zip found in the download.");
        var directorySize = BitConverter.ToUInt32(file, end + 12);
        var directoryOffset = BitConverter.ToUInt32(file, end + 16);
        var start = end - (long)directorySize - directoryOffset;
        var stop = end + 22 + BitConverter.ToUInt16(file, end + 20);
        if (start < 0 || stop > file.Length) throw new InvalidDataException("The download's zip is damaged.");
        return new MemoryStream(file, (int)start, stop - (int)start, writable: false);
    }

    /// <summary>Writes the settings for one look. Called before each launch, because ReShade rewrites them.</summary>
    public static void Configure(string dir, string look)
    {
        var preset = Preset(look) ?? throw new ArgumentException($"Unknown look '{look}'.", nameof(look));
        File.WriteAllText(Path.Combine(dir, "look.ini"), preset);
        File.WriteAllText(Path.Combine(dir, "ReShade.ini"), """
            [ADDON]
            DisabledAddons=Generic Depth

            [GENERAL]
            EffectSearchPaths=.\shaders
            TextureSearchPaths=.\shaders
            PresetPath=.\look.ini
            PerformanceMode=1
            PreprocessorDefinitions=RESHADE_DEPTH_INPUT_IS_REVERSED=0,RESHADE_DEPTH_LINEARIZATION_FAR_PLANE=255

            [OVERLAY]
            TutorialProgress=4
            ShowClock=0
            ShowFPS=0
            ShowPresetName=0
            ShowPresetTransitionMessage=0
            ShowScreenshotMessage=0

            """);
    }

    private static string? Preset(string look) => look switch
    {
        "crisp" => """
            Techniques=LumaSharpen@LumaSharpen.fx,Vibrance@Vibrance.fx
            TechniqueSorting=LumaSharpen@LumaSharpen.fx,Vibrance@Vibrance.fx

            [LumaSharpen.fx]
            sharp_strength=0.800000

            [Vibrance.fx]
            Vibrance=0.250000
            """,
        "warm" => """
            Techniques=LiftGammaGain@LiftGammaGain.fx,Curves@Curves.fx,Vignette@Vignette.fx
            TechniqueSorting=LiftGammaGain@LiftGammaGain.fx,Curves@Curves.fx,Vignette@Vignette.fx

            [LiftGammaGain.fx]
            RGB_Gain=1.060000,1.010000,0.930000

            [Curves.fx]
            Contrast=0.350000

            [Vignette.fx]
            Amount=-0.800000
            """,
        _ => null,
    };
}
