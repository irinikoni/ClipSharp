using ClipSharp.Core.Archive;
using ClipSharp.Core.Win32;
using Xunit;

namespace ClipSharp.Core.Tests;

/// <summary>Repair must share the copy live CS2 keeps on disk anyway, and never touch the live install.</summary>
public sealed class ArchiveHealthLiveTests : IDisposable
{
    private const int Big = 2 * 1024 * 1024;
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), $"clipsharp-health-live-{Guid.NewGuid():N}");
    private readonly string _root;
    private readonly string _liveCsgo;

    public ArchiveHealthLiveTests()
    {
        _root = Path.Combine(_tmp, "archive");
        _liveCsgo = Path.Combine(_tmp, "live", "game", "csgo");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_liveCsgo);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { }
    }

    private static byte[] Bytes(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        return data;
    }

    private static string Write(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    private string Live(string rel) => Path.Combine(_liveCsgo, rel);
    private string Anchor(string build, string rel) => Path.Combine(_root, "anchors", build, "game", "csgo", rel);

    private static (uint, uint, uint) Id(string path)
    {
        Assert.True(NativeMethods.TryGetFileInfo(path, out var id, out _, out _));
        return id;
    }

    private Task<ArchiveHealthReport> Scan() =>
        ArchiveHealthService.ScanAsync(_root, CancellationToken.None, liveCsgoDir: _liveCsgo);

    private Task<ArchiveRepairResult> Repair(Func<bool>? idle = null) =>
        ArchiveHealthService.RepairAsync(_root, CancellationToken.None, liveCsgoDir: _liveCsgo, isLiveIdle: idle ?? (() => true));

    [Fact]
    public async Task Repair_KeepsSnapshotLinkedToLive_AndMovesOtherBuildsOntoIt()
    {
        // "branch_" sorts before "live_": choosing by name used to move live_2 off the live copy.
        var data = Bytes(Big);
        var live = Write(Live("pak01_000.vpk"), data);
        var snapshot = Anchor("live_2", "pak01_000.vpk");
        NativeMethods.CreateHardLinkOrThrow(snapshot, live);
        var branch = Write(Anchor("branch_1", "pak01_000.vpk"), data);
        var liveId = Id(live);

        Assert.Equal(Big, (await Scan()).ReclaimableDuplicateBytes);
        var result = await Repair();

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.RepairedFiles);
        Assert.Equal(Big, result.ReclaimedBytes);
        Assert.Equal([liveId, liveId, liveId], new[] { Id(live), Id(snapshot), Id(branch) });
        Assert.Equal(data, File.ReadAllBytes(branch));
        Assert.Equal(0, (await Scan()).ReclaimableDuplicateBytes);
        Assert.Equal(0, (await Repair()).RepairedFiles);
    }

    [Fact]
    public async Task Repair_RelinksBuildsThatLostTheirLinkToLive()
    {
        // The state the old repair left behind: two builds share a copy, live has its own.
        var data = Bytes(Big);
        var live = Write(Live("maps/de_test.vpk"), data);
        var branch = Write(Anchor("branch_1", "maps/de_test.vpk"), data);
        var snapshot = Anchor("live_2", "maps/de_test.vpk");
        NativeMethods.CreateHardLinkOrThrow(snapshot, branch);
        var liveId = Id(live);

        var report = await Scan();
        Assert.Equal(Big, report.ReclaimableDuplicateBytes);
        Assert.Equal(2, report.ScannedFiles); // live files are not part of the archive totals

        var result = await Repair();
        Assert.Empty(result.Errors);
        Assert.Equal(2, result.RepairedFiles);
        Assert.Equal(Big, result.ReclaimedBytes);
        Assert.Equal([liveId, liveId, liveId], new[] { Id(live), Id(branch), Id(snapshot) });
    }

    [Fact]
    public async Task Repair_LeavesDifferentSmallAndMutableFilesIndependent()
    {
        var a = Bytes(Big);
        var b = (byte[])a.Clone();
        b[^1] ^= 0xFF;
        var small = Bytes(4096);
        var pairs = new[]
        {
            (Write(Live("changed.vpk"), a), Write(Anchor("b1", "changed.vpk"), b)),
            (Write(Live("small.txt"), small), Write(Anchor("b1", "small.txt"), small)),
            (Write(Live("cfg/big.cfg"), Bytes(Big + 1)), Write(Anchor("b1", "cfg/big.cfg"), File.ReadAllBytes(Live("cfg/big.cfg")))),
        };

        Assert.Equal(0, (await Scan()).ReclaimableDuplicateBytes);
        Assert.Equal(0, (await Repair()).RepairedFiles);
        foreach (var (live, archived) in pairs)
            Assert.NotEqual(Id(live), Id(archived));
        Assert.Equal(b, File.ReadAllBytes(Anchor("b1", "changed.vpk")));
    }

    [Fact]
    public async Task Repair_RefusesWhileSteamIsNotIdle_AndStopsIfAnUpdateStarts()
    {
        var data = Bytes(Big);
        var live = Write(Live("pak01_001.vpk"), data);
        var archived = Write(Anchor("b1", "pak01_001.vpk"), data);
        var before = Id(archived);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Repair(() => false));

        int calls = 0;
        var stopped = await Repair(() => calls++ == 0);
        Assert.Equal(0, stopped.RepairedFiles);
        Assert.Contains(stopped.Errors, e => e.Contains("Steam started updating"));
        Assert.Equal(before, Id(archived));
        Assert.NotEqual(Id(live), Id(archived));
    }
}
