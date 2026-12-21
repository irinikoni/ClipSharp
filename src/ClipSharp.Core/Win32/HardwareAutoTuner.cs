using System.Globalization;
using System.Runtime.InteropServices;
using ClipSharp.Core.Config;

namespace ClipSharp.Core.Win32;

public sealed record HardwareProfile(
    int CpuThreads,
    double TotalRamGb,
    double AvailableRamGb,
    int ScanParallelism,
    int ThumbParallelism,
    bool HasHardwareEncoder,
    string EncoderLabel)
{
    public string Summary => string.Create(
        CultureInfo.InvariantCulture,
        $"{CpuThreads}T · {TotalRamGb:0} GB RAM · Scan ×{ScanParallelism} · {EncoderLabel}");
}

/// <summary>
/// Fast, zero-WMI hardware probe and concurrency tuner. Runs once per app startup (visible or
/// headless tray launch) to size worker pools safely for the host PC, and applies smart defaults
/// only on the very first run before a user settings file exists.
/// </summary>
public static class HardwareAutoTuner
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static (double TotalGb, double AvailableGb) ReadSystemMemoryGb()
    {
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                const double gb = 1024.0 * 1024.0 * 1024.0;
                return (Math.Round(status.ullTotalPhys / gb, 1), Math.Round(status.ullAvailPhys / gb, 1));
            }
        }
        catch { }
        return (16.0, 8.0);
    }

    public static HardwareProfile Detect(bool hasHardwareEncoder = false, string encoderLabel = "CPU libx264")
    {
        var (totalGb, availGb) = ReadSystemMemoryGb();
        return ComputeProfile(Environment.ProcessorCount, totalGb, availGb, hasHardwareEncoder, encoderLabel);
    }

    /// <summary>
    /// Calibrated against a 6-demo (1.12 GiB) CS2 DemoFile benchmark on 16T/32GB:
    /// 1→9.57s (19 MB), 2→4.96s (31 MB), 4→3.76s (48 MB), 6→2.27s (80 MB managed delta).
    /// </summary>
    public static HardwareProfile ComputeProfile(
        int cpuThreads,
        double totalRamGb,
        double availableRamGb,
        bool hasHardwareEncoder,
        string encoderLabel)
    {
        int threads = Math.Max(1, cpuThreads);
        double total = Math.Max(1.0, totalRamGb);
        double avail = Math.Max(0.5, availableRamGb);

        int scanPar;
        if (threads <= 2 || total < 6.0 || avail < 1.5)
            scanPar = 1;
        else if (threads <= 4 || total < 10.0 || avail < 3.0)
            scanPar = 2;
        else if (threads <= 8 || total < 16.0)
            scanPar = 4;
        else if (threads >= 24 && total >= 32.0 && avail >= 8.0)
            scanPar = 8;
        else if (threads >= 12 && total >= 16.0 && avail >= 4.0)
            scanPar = 6;
        else
            scanPar = 4;

        int thumbPar;
        if (threads <= 4 || total < 8.0)
            thumbPar = 2;
        else if (threads >= 12 && total >= 16.0)
            thumbPar = 6;
        else
            thumbPar = 4;

        return new HardwareProfile(threads, total, avail, scanPar, thumbPar, hasHardwareEncoder, encoderLabel);
    }

    /// <summary>
    /// Releases idle committed/working-set pages back to Windows after heavy bursts (demo scans,
    /// hiding to tray). Safe no-op on error.
    /// </summary>
    /// <summary>
    /// Gives memory back to Windows after a scan or when hiding. Aggressive is the only GC mode that
    /// also releases the free heap space, which would otherwise stay reserved after every scan.
    /// </summary>
    public static void TrimWorkingSet()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            _ = K32EmptyWorkingSet(GetCurrentProcess());
        }
        catch { }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Applies hardware-matched initial defaults for brand-new installations only.
    /// Never called when an existing <c>settings.json</c> is present.
    /// </summary>
    public static AppSettings ApplyFirstRunDefaults(AppSettings fresh, HardwareProfile profile)
    {
        var tuned = fresh.Clone();
        tuned.GpuEncode = profile.HasHardwareEncoder;
        tuned.Blur = (profile.HasHardwareEncoder || profile.CpuThreads >= 8) && profile.TotalRamGb >= 8.0;
        tuned.BlurInterpFps = profile.HasHardwareEncoder && profile.CpuThreads >= 12 ? 600 : 480;
        tuned.GraphicsPreset = profile.HasHardwareEncoder ? "max-fast" : "user";
        return tuned;
    }
}
