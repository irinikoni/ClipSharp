using ClipSharp.Core.Config;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Win32;
using Xunit;

namespace ClipSharp.Core.Tests;

public class HudTelemetryTests
{
    [Fact]
    public void EveryVariant_HidesNetworkAndFrameTimeReadouts()
    {
        foreach (var variant in VariantDefinitions.All)
        {
            var cmds = ClipRecorderService.BuildConvarList(VariantDefinitions.ApplyVariantOverrides(new AppSettings(), variant.Id));
            Assert.Contains("cl_hud_telemetry_frametime_show 0", cmds);
            Assert.Contains("cl_hud_telemetry_ping_show 0", cmds);
            Assert.Contains("cl_hud_telemetry_net_misdelivery_show 0", cmds);
            Assert.Contains("cl_hud_telemetry_net_quality_graph_show 0", cmds);
            Assert.Contains("cl_hud_telemetry_serverrecvmargin_graph_show 0", cmds);
        }
    }

    // CS2 saves these settings, so the render must restore the file that holds them.
    [Fact]
    public void TheUsersReadoutSettings_AreBackedUp() =>
        Assert.Contains("cs2_machine_convars.vcfg", SafeConfigGuard.TrackedFiles);
}
