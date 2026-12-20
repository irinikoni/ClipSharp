using CS2Clipper.Core.Demos;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class ArchiveDemoImporterTests
{
    private static void FakeDemo(string path, int size = 4096)
    {
        var bytes = new byte[size];
        "PBDEMS2\0"u8.CopyTo(bytes);
        File.WriteAllBytes(path, bytes);
    }

    [Theory]
    [InlineData(@"C:\_clip_tmp_0123abcd.dem", false)]
    [InlineData(@"C:\match730_1_2_3.dem.info", false)]
    [InlineData(@"C:\match730_1_2_3.dem", true)]
    public void Render_Temp_Copies_Are_Never_Imported(string path, bool expected) =>
        Assert.Equal(expected, ArchiveDemoImporter.IsImportCandidate(path));

    [Fact]
    public void Only_AutoSync_Demos_Are_Disposable()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "sync_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            using var ledger = new CS2Clipper.Core.Data.MatchLedgerStore(Path.Combine(tmp, "l.db"));
            var synced = Path.Combine(tmp, "demos", "14202", "synced.dem");
            ledger.UpsertMatch(new CS2Clipper.Core.Data.MatchRecord("m", 1, "c", "valve", 1, "de_x", 1, "kept", 0, 0, "[]", synced, null));
            Assert.True(ledger.IsSyncedDemoPath(synced.ToUpperInvariant()));
            Assert.False(ledger.IsSyncedDemoPath(Path.Combine(tmp, "demos", "14202", "imported_replay.dem")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void Move_Copy_Duplicate_And_Sidecar()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "imp_" + Guid.NewGuid().ToString("N"));
        var replays = Path.Combine(tmp, "replays");
        var demos = Path.Combine(tmp, "archive", "demos");
        Directory.CreateDirectory(replays);
        try
        {
            var a = Path.Combine(replays, "match730_a.dem");
            FakeDemo(a);
            File.WriteAllText(a + ".info", "info");
            Assert.True(ArchiveDemoImporter.IsReady(a));

            var dest = ArchiveDemoImporter.Import(a, demos, move: true);
            Assert.Equal(Path.Combine(demos, "unknown", "match730_a.dem"), dest);
            Assert.False(File.Exists(a));
            Assert.False(File.Exists(a + ".info"));
            Assert.True(File.Exists(dest + ".info"));

            // Already archived: returned unchanged.
            Assert.Equal(dest, ArchiveDemoImporter.Import(dest, demos, move: true));

            // Same name and size again: duplicate source removed, archive copy kept.
            FakeDemo(a);
            Assert.Equal(dest, ArchiveDemoImporter.Import(a, demos, move: true));
            Assert.False(File.Exists(a));

            // Same name, different size: kept side by side.
            FakeDemo(a, 8192);
            var second = ArchiveDemoImporter.Import(a, demos, move: false);
            Assert.EndsWith("match730_a_1.dem", second);
            Assert.True(File.Exists(a)); // copy leaves the original

            // Locked file is not ready.
            using (new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.False(ArchiveDemoImporter.IsReady(a));
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
