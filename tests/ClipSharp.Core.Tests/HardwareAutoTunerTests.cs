using ClipSharp.Core.Config;
using ClipSharp.Core.Win32;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class HardwareAutoTunerTests
{
    [Fact]
    public void ComputeProfile_Scales_Safely_Across_Hardware_Tiers()
    {
        var low = HardwareAutoTuner.ComputeProfile(4, 8.0, 2.5, false, "CPU libx264");
        Assert.Equal(2, low.ScanParallelism);
        Assert.Equal(2, low.ThumbParallelism);

        var mid = HardwareAutoTuner.ComputeProfile(8, 16.0, 8.0, true, "NVIDIA NVENC");
        Assert.Equal(4, mid.ScanParallelism);
        Assert.Equal(4, mid.ThumbParallelism);

        var high = HardwareAutoTuner.ComputeProfile(16, 32.0, 16.0, true, "NVIDIA NVENC");
        Assert.Equal(6, high.ScanParallelism);
        Assert.Equal(6, high.ThumbParallelism);

        var veryLowMem = HardwareAutoTuner.ComputeProfile(16, 32.0, 1.0, true, "NVIDIA NVENC");
        Assert.Equal(1, veryLowMem.ScanParallelism);
    }

    [Fact]
    public void TrimWorkingSet_GivesScanMemoryBackToWindows()
    {
        static void Allocate()
        {
            var buffers = new List<byte[]>();
            for (int i = 0; i < 3000; i++) buffers.Add(new byte[64 * 1024]); // ~190 MB, like a large scan
            GC.KeepAlive(buffers);
        }
        Allocate();
        GC.Collect();
        long before = GC.GetGCMemoryInfo(GCKind.Any).TotalCommittedBytes;
        HardwareAutoTuner.TrimWorkingSet();
        long after = GC.GetGCMemoryInfo(GCKind.Any).TotalCommittedBytes;
        Assert.True(after < 100L << 20, $"committed heap {before >> 20} MB -> {after >> 20} MB");
    }

    [Fact]
    public void ApplyFirstRunDefaults_Adapts_To_Hardware_Without_Breaking_Values()
    {
        var fresh = new AppSettings();
        var weak = HardwareAutoTuner.ComputeProfile(4, 8.0, 4.0, false, "CPU libx264");
        var weakDefaults = HardwareAutoTuner.ApplyFirstRunDefaults(fresh, weak);
        Assert.False(weakDefaults.GpuEncode);
        Assert.False(weakDefaults.Blur);
        Assert.Equal(480, weakDefaults.BlurInterpFps);
        Assert.Equal("user", weakDefaults.GraphicsPreset);

        var strong = HardwareAutoTuner.ComputeProfile(16, 32.0, 20.0, true, "NVIDIA NVENC");
        var strongDefaults = HardwareAutoTuner.ApplyFirstRunDefaults(fresh, strong);
        Assert.True(strongDefaults.GpuEncode);
        Assert.True(strongDefaults.Blur);
        Assert.Equal(600, strongDefaults.BlurInterpFps);
        Assert.Equal("max-fast", strongDefaults.GraphicsPreset);
    }

    [Fact]
    public void Detect_Reads_Real_Memory_And_Produces_Summary()
    {
        var p = HardwareAutoTuner.Detect();
        Assert.True(p.CpuThreads >= 1);
        Assert.True(p.TotalRamGb >= 1.0);
        Assert.InRange(p.ScanParallelism, 1, 8);
        Assert.Contains("RAM", p.Summary);
    }
}
