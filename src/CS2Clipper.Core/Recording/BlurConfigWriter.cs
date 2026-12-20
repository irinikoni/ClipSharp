using System.Globalization;
using CS2Clipper.Core.Config;

namespace CS2Clipper.Core.Recording;

public static class BlurConfigWriter
{
    public static void Write(string dstPath, AppSettings settings, bool gpuEncode)
    {
        var blurAmount = settings.BlurAmount.ToString(CultureInfo.InvariantCulture);
        var blurOutputFps = settings.BlurOutputFps.ToString(CultureInfo.InvariantCulture);
        var blurInterpFps = settings.BlurInterpFps.ToString(CultureInfo.InvariantCulture);
        var quality = settings.Quality.ToString(CultureInfo.InvariantCulture);
        var blurBlockSize = settings.BlurBlockSize.ToString(CultureInfo.InvariantCulture);

        var cfg = $"""
            [blur v2.45]

            - blur
            blur: true
            blur amount: {blurAmount}
            blur output fps: {blurOutputFps}
            blur weighting: {settings.BlurWeighting}
            blur gamma: 1

            - interpolation
            interpolate: {(settings.BlurInterpolate ? "true" : "false")}
            interpolated fps: {blurInterpFps}
            interpolation method: svp

            - pre-interpolation
            pre-interpolate: false
            pre-interpolated fps: 360

            - deduplication
            deduplicate: true
            deduplicate method: svp

            - rendering
            encode preset: h264
            quality: {quality}
            preview: false
            detailed filenames: false
            copy dates: false

            - gpu acceleration
            gpu decoding: true
            gpu interpolation: true
            gpu encoding: {(gpuEncode ? "true" : "false")}

            - timescale
            timescale: false
            input timescale: 1
            output timescale: 1
            adjust timescaled audio pitch: false

            - filters
            filters: false
            brightness: 1
            saturation: 1
            contrast: 1

            - advanced
            advanced: false

            - advanced deduplication
            deduplicate range: 2
            deduplicate threshold: 0.001

            - advanced rendering
            video container: mp4
            custom ffmpeg filters: 
            debug: false

            - advanced blur
            blur weighting gaussian std dev: 1
            blur weighting gaussian mean: 2
            blur weighting gaussian bound: [0,2]

            - advanced interpolation
            svp interpolation preset: weak
            svp interpolation algorithm: 13
            interpolation block size: {blurBlockSize}
            interpolation mask area: 0
            rife model: rife-v4.26_ensembleFalse

            - manual svp override
            manual svp: false
            super string: 
            vectors string: 
            smooth string: 
            """;

        File.WriteAllText(dstPath, cfg);
    }
}
