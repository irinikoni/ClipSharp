using CS2Clipper.App;
using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Deps;
using CS2Clipper.Core.Steam;
using Xunit;

namespace CS2Clipper.App.Tests;

public sealed class IpcJsonTests
{
    [Fact]
    public void QrState_SerializesSteamIdAsExactString()
    {
        var node = IpcJson.ToNode(new QrLoginState(
            Running: false,
            LoggedIn: true,
            QrDataUri: null,
            AccountName: "player",
            SteamId64: 76561198012345678UL,
            Message: "Signed in",
            Error: null));

        Assert.Equal("76561198012345678", node["steamid64"]!.GetValue<string>());
        Assert.True(node["logged_in"]!.GetValue<bool>());
        Assert.Equal("player", node["account_name"]!.GetValue<string>());
    }

    [Fact]
    public void InstallPlan_ProjectsComponentPayloads()
    {
        var node = IpcJson.ToNode(new InstallPlan(
            new InstallPlanItem("1.2.3", "https://example.test/blur", 4.5, "blur notes"),
            new InstallPlanItem("7.1", "https://example.test/ffmpeg", 80.0, "ffmpeg notes")));

        Assert.Equal("1.2.3", node["blur"]!["version"]!.GetValue<string>());
        Assert.Equal(4.5, node["blur"]!["size_mb"]!.GetValue<double>());
        Assert.Equal("7.1", node["ffmpeg"]!["version"]!.GetValue<string>());
        Assert.Equal("ffmpeg notes", node["ffmpeg"]!["notes"]!.GetValue<string>());
    }

    [Fact]
    public void InstallProgress_PreservesStatusFields()
    {
        var node = IpcJson.ToNode(new InstallProgress(true, false, 42, "Downloading", "warning"));

        Assert.True(node["running"]!.GetValue<bool>());
        Assert.False(node["done"]!.GetValue<bool>());
        Assert.Equal(42, node["pct"]!.GetValue<int>());
        Assert.Equal("Downloading", node["message"]!.GetValue<string>());
        Assert.Equal("warning", node["error"]!.GetValue<string>());
    }

    [Fact]
    public void SyncStatus_PreservesCounters()
    {
        var node = IpcJson.ToNode(new SyncStatus(true, 1, 2, 3, 4, "Syncing", null));

        Assert.True(node["running"]!.GetValue<bool>());
        Assert.Equal(1, node["checked"]!.GetValue<int>());
        Assert.Equal(2, node["kept"]!.GetValue<int>());
        Assert.Equal(3, node["discarded"]!.GetValue<int>());
        Assert.Equal(4, node["expired"]!.GetValue<int>());
    }

    [Fact]
    public void AutomaticStatus_PreservesConfirmationAndDeltaFields()
    {
        var status = new GuidedSnapshotStatus(true, "awaiting_confirmation", "1.41.6.7", 14167, 20, "Confirm", null)
        {
            Mode = "automatic",
            AwaitingConfirmation = true,
            BasePackId = "14163",
            BaseProtocol = 14163,
            ReusedBytes = 1000,
            FallbackReusedBytes = 250,
            HardlinkBytes = 900,
            ChangedDataBytes = 500,
            AdditionalDiskBytes = 600,
            DownloadedBytes = 123,
            QrAscii = "████",
            CanFallbackGuided = true,
        };

        var node = IpcJson.ToNode(status);

        Assert.Equal("automatic", node["mode"]!.GetValue<string>());
        Assert.True(node["awaiting_confirmation"]!.GetValue<bool>());
        Assert.Equal("14163", node["base_pack_id"]!.GetValue<string>());
        Assert.Equal(14163, node["base_protocol"]!.GetValue<int>());
        Assert.Equal(1000L, node["reused_bytes"]!.GetValue<long>());
        Assert.Equal(250L, node["fallback_reused_bytes"]!.GetValue<long>());
        Assert.Equal(900L, node["hardlink_bytes"]!.GetValue<long>());
        Assert.Equal(500L, node["changed_data_bytes"]!.GetValue<long>());
        Assert.Equal(600L, node["additional_disk_bytes"]!.GetValue<long>());
        Assert.Equal(123L, node["downloaded_bytes"]!.GetValue<long>());
        Assert.Equal("████", node["qr_ascii"]!.GetValue<string>());
        Assert.True(node["can_fallback_guided"]!.GetValue<bool>());
    }

    [Fact]
    public void GuidedStatus_PreservesPhaseAndTarget()
    {
        var node = IpcJson.ToNode(new GuidedSnapshotStatus(true, "downloading", "beta", 12345, 60, "Working", null));

        Assert.Equal("downloading", node["phase"]!.GetValue<string>());
        Assert.Equal("beta", node["branch_name"]!.GetValue<string>());
        Assert.Equal(12345, node["target_protocol"]!.GetValue<int>());
        Assert.Equal(60, node["pct"]!.GetValue<int>());
    }
}
