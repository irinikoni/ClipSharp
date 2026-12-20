using System.Diagnostics;
using System.Globalization;

namespace CS2Clipper.Core.Recording;

public sealed record EncoderInfo(string Encoder, string Label, bool IsHardware);

public static class HardwareEncoderProbe
{
    public static EncoderInfo Detect(string ffmpegPath, bool allowGpu = true)
    {
        if (allowGpu && File.Exists(ffmpegPath))
        {
            (string Enc, string Label)[] candidates =
            [
                ("h264_nvenc", "NVIDIA NVENC"),
                ("h264_amf", "AMD AMF"),
                ("h264_qsv", "Intel QuickSync"),
            ];
            foreach (var (enc, label) in candidates)
            {
                if (ProbeEncoder(ffmpegPath, enc))
                    return new EncoderInfo(enc, label, true);
            }
        }
        return new EncoderInfo("libx264", "CPU libx264", false);
    }

    private static bool ProbeEncoder(string ffmpegPath, string encoder)
    {
        Process? p = null;
        try
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("lavfi");
            psi.ArgumentList.Add("-i");
            // NVENC rejects frames below ~145x49 ("Frame Dimension less than the minimum supported
            // value"); a 128x128 probe made every NVIDIA GPU look unsupported and forced CPU encodes.
            psi.ArgumentList.Add("color=c=black:s=256x256:d=0.1");
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add(encoder);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("null");
            psi.ArgumentList.Add("NUL");

            p = Process.Start(psi);
            if (p == null) return false;
            if (!p.WaitForExit(5000))
            {
                ClipRecorderService.KillAndWait(p);
                return false;
            }
            return p.ExitCode == 0;
        }
        catch
        {
            ClipRecorderService.KillAndWait(p);
            return false;
        }
        finally
        {
            p?.Dispose();
        }
    }

    public static List<string> BuildVideoArgs(string encoder, int quality = 16, int? bitrateKbps = null)
    {
        if (bitrateKbps.HasValue)
        {
            var br = bitrateKbps.Value;
            List<string> rate =
            [
                "-b:v", FormattableString.Invariant($"{br}k"),
                "-maxrate", FormattableString.Invariant($"{(int)(br * 1.2)}k"),
                "-bufsize", FormattableString.Invariant($"{br * 2}k"),
            ];
            return encoder switch
            {
                "h264_nvenc" => ["-c:v", "h264_nvenc", "-preset", "p5", .. rate],
                "h264_amf" => ["-c:v", "h264_amf", "-quality", "quality", .. rate],
                "h264_qsv" => ["-c:v", "h264_qsv", "-preset", "medium", .. rate],
                _ => ["-c:v", "libx264", "-preset", "medium", .. rate],
            };
        }

        var qualityText = quality.ToString(CultureInfo.InvariantCulture);
        return encoder switch
        {
            "h264_nvenc" => ["-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", qualityText, "-b:v", "0"],
            "h264_amf" => ["-c:v", "h264_amf", "-quality", "quality", "-rc", "cqp", "-qp_i", qualityText, "-qp_p", qualityText],
            "h264_qsv" => ["-c:v", "h264_qsv", "-preset", "medium", "-global_quality", qualityText],
            _ => ["-c:v", "libx264", "-preset", "medium", "-crf", qualityText, "-profile:v", "high", "-level", "4.2"],
        };
    }
}
