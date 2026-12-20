using CS2Clipper.Core.Recording;

namespace CS2Clipper.App;

/// <summary>Caches the expensive ffmpeg encoder probe by path and GPU preference.</summary>
internal sealed class EncoderProvider
{
    private readonly object _gate = new();
    private (string FfmpegPath, bool AllowGpu, EncoderInfo Info)? _cache;

    internal EncoderInfo Get(string? ffmpegPath, bool allowGpu)
    {
        if (string.IsNullOrEmpty(ffmpegPath))
            return new EncoderInfo("libx264", "FFmpeg Missing", false);
        lock (_gate)
        {
            if (_cache is { } cached &&
                string.Equals(cached.FfmpegPath, ffmpegPath, StringComparison.OrdinalIgnoreCase) &&
                cached.AllowGpu == allowGpu)
                return cached.Info;

            var info = HardwareEncoderProbe.Detect(ffmpegPath, allowGpu);
            _cache = (ffmpegPath, allowGpu, info);
            return info;
        }
    }
}
