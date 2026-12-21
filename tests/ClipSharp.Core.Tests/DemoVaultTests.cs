using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipSharp.Core.Archive;
using ClipSharp.Core.Config;
using ClipSharp.Core.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class DemoVaultTests : IDisposable
{
    private readonly string _tmpDir;
    private readonly string _archiveRoot;
    private readonly string _demosDir;
    private readonly string _restoreDir;
    private readonly string _dbPath;

    public DemoVaultTests()
    {
        _tmpDir = Path.Combine(Path.GetTempPath(), $"clipsharp-vault-test-{Guid.NewGuid():N}");
        _archiveRoot = Path.Combine(_tmpDir, "archive");
        _demosDir = Path.Combine(_archiveRoot, "demos", "14030");
        _restoreDir = Path.Combine(_tmpDir, "restore");
        _dbPath = Path.Combine(_tmpDir, "matches.db");
        Directory.CreateDirectory(_demosDir);
        Directory.CreateDirectory(_restoreDir);
    }

    public void Dispose()
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        try
        {
            if (Directory.Exists(_tmpDir))
                Directory.Delete(_tmpDir, recursive: true);
        }
        catch { }
    }

    private static byte[] CreateSampleDemoBytes(int size = 4096)
    {
        var data = new byte[size];
        var hdr = "PBDEMS2\0"u8;
        hdr.CopyTo(data);
        // Mix repeating compressible pattern and pseudo-random bytes.
        for (int i = hdr.Length; i < data.Length; i++)
            data[i] = (byte)((i * 31 + (i / 17)) & 0xFF);
        return data;
    }

    private string WriteSampleDemo(string fileName, byte[] content)
    {
        var path = Path.Combine(_demosDir, fileName);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static MatchRecord MakeMatch(string matchId, string status, string? demPath, int protocol = 14030, ulong? sid = 76561198000000001, string? shareCode = "CSGO-abcde-fghij-klmno-pqrst-uvwxy", long? playedAt = null)
        => new(
            MatchId: matchId,
            SteamId64: sid,
            ShareCode: shareCode,
            Source: "valve",
            PlayedAtUtc: playedAt ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            MapName: "de_mirage",
            NetworkProtocol: protocol,
            Status: status,
            BestScore: status == "kept" ? 80 : 0,
            BestKills: status == "kept" ? 4 : 0,
            BestTagsJson: "[]",
            DemPath: demPath,
            SummaryJson: null);

    [Fact]
    public async Task VaultAndRestore_RoundTripsByteExact()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var original = CreateSampleDemoBytes(16384);
        var expectedSha = Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant();
        var demPath = WriteSampleDemo("match_mirage_001.dem", original);
        ledger.UpsertMatch(MakeMatch("3700000000000000001", "kept", demPath));

        var vault = new DemoVaultService(_archiveRoot, ledger);
        var entry = await vault.VaultAsync("3700000000000000001", demPath, 14030, CancellationToken.None);

        Assert.False(File.Exists(demPath));
        Assert.True(File.Exists(entry.VaultPath));
        Assert.EndsWith(".dem.gz", entry.VaultPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectedSha, entry.Sha256);
        Assert.Equal("match_mirage_001.dem", entry.OrigName);
        Assert.Equal(Path.Combine(_archiveRoot, "vault", "14030", "3700000000000000001.dem.gz"), entry.VaultPath);

        var rec = ledger.GetMatch("3700000000000000001");
        Assert.NotNull(rec);
        Assert.Equal("kept", rec!.Status);
        Assert.Equal(entry.VaultPath, rec.VaultPath);
        Assert.Equal(expectedSha, rec.VaultSha256);
        Assert.Equal("match_mirage_001.dem", rec.VaultOrigName);

        var restoredPath = await vault.RestoreAsync("3700000000000000001", _restoreDir, CancellationToken.None);
        Assert.Equal(Path.Combine(_restoreDir, "match_mirage_001.dem"), restoredPath);
        Assert.True(File.Exists(restoredPath));
        Assert.Equal(original, File.ReadAllBytes(restoredPath));
        // Vault backup remains intact after restore.
        Assert.True(File.Exists(entry.VaultPath));
    }

    [Fact]
    public async Task Vault_WhenVerifyFailsOrCorruptTemp_PreservesOriginalDemoAndCleansTmp()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var original = CreateSampleDemoBytes(8192);
        var demPath = WriteSampleDemo("keep_me.dem", original);
        ledger.UpsertMatch(MakeMatch("3700000000000000002", "kept", demPath));

        var vault = new DemoVaultService(_archiveRoot, ledger)
        {
            BeforeVerifyHook = tmpPath =>
            {
                // Flip a byte inside the compressed temp archive before decompress-verify runs.
                var bytes = File.ReadAllBytes(tmpPath);
                bytes[bytes.Length / 2] ^= 0xFF;
                File.WriteAllBytes(tmpPath, bytes);
            },
        };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            vault.VaultAsync("3700000000000000002", demPath, 14030, CancellationToken.None));

        Assert.True(File.Exists(demPath));
        Assert.Equal(original, File.ReadAllBytes(demPath));

        var rec = ledger.GetMatch("3700000000000000002");
        Assert.NotNull(rec);
        Assert.Null(rec!.VaultPath);
        Assert.Null(rec.VaultSha256);
        Assert.Null(rec.VaultOrigName);

        var protoDir = Path.Combine(_archiveRoot, "vault", "14030");
        Assert.Empty(Directory.Exists(protoDir) ? Directory.GetFiles(protoDir) : []);
    }

    [Fact]
    public async Task Restore_WhenArchiveCorrupt_FailsWithoutOverwritingExistingDemo()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var original = CreateSampleDemoBytes(8192);
        var demPath = WriteSampleDemo("corrupt_test.dem", original);
        ledger.UpsertMatch(MakeMatch("3700000000000000003", "kept", demPath));

        var vault = new DemoVaultService(_archiveRoot, ledger);
        var entry = await vault.VaultAsync("3700000000000000003", demPath, 14030, CancellationToken.None);

        // Put an existing demo file at the destination path.
        var existingContent = Encoding.UTF8.GetBytes("EXISTING_DEMO_DATA");
        var existingTarget = Path.Combine(_restoreDir, "corrupt_test.dem");
        File.WriteAllBytes(existingTarget, existingContent);

        // Corrupt the stored .dem.gz archive.
        var gzBytes = File.ReadAllBytes(entry.VaultPath);
        gzBytes[^1] ^= 0xAA;
        gzBytes[gzBytes.Length / 2] ^= 0x55;
        File.WriteAllBytes(entry.VaultPath, gzBytes);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            vault.RestoreAsync("3700000000000000003", _restoreDir, CancellationToken.None));

        Assert.Equal(existingContent, File.ReadAllBytes(existingTarget));
        Assert.True(File.Exists(entry.VaultPath));
        Assert.Empty(Directory.GetFiles(_restoreDir, "*.tmp*"));

        // Also test corrupt archive into an empty target directory: leaves no partial .dem or .tmp.
        var emptyDir = Path.Combine(_tmpDir, "empty_restore");
        Directory.CreateDirectory(emptyDir);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            vault.RestoreAsync("3700000000000000003", emptyDir, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(emptyDir));
        Assert.True(File.Exists(entry.VaultPath));
    }

    [Fact]
    public void MatchLedgerStore_VaultColumns_PreserveDiscardedStatusQueries()
    {
        // Create a pre-vault legacy schema without vault_path / vault_sha256 / vault_orig_name.
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE matches (
                    match_id TEXT PRIMARY KEY,
                    steamid64 TEXT,
                    share_code TEXT,
                    source TEXT NOT NULL,
                    played_at_utc INTEGER,
                    map TEXT NOT NULL,
                    network_protocol INTEGER,
                    status TEXT NOT NULL,
                    best_score INTEGER NOT NULL DEFAULT 0,
                    best_kills INTEGER NOT NULL DEFAULT 0,
                    best_tags TEXT NOT NULL DEFAULT '[]',
                    dem_path TEXT,
                    summary_json TEXT
                );
                """;
            cmd.ExecuteNonQuery();
        }

        // Open twice to verify migration is idempotent.
        using (var first = new MatchLedgerStore(_dbPath)) { }
        using var ledger = new MatchLedgerStore(_dbPath);

        const ulong sid = 76561198000000009;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        ledger.UpsertMatch(MakeMatch("3700000000000000004", "discarded", null, sid: sid, playedAt: now));
        var fakeVault = Path.Combine(_archiveRoot, "vault", "14030", "3700000000000000004.dem.gz");
        var fakeSha = new string('a', 64);

        ledger.SetVaultInfo("3700000000000000004", fakeVault, fakeSha, "discarded_match.dem");

        var vaulted = ledger.ListVaultedMatches();
        var item = Assert.Single(vaulted);
        Assert.Equal("3700000000000000004", item.MatchId);
        Assert.Equal("discarded", item.Status);
        Assert.Equal(fakeVault, item.VaultPath);
        Assert.Equal(fakeSha, item.VaultSha256);
        Assert.Equal("discarded_match.dem", item.VaultOrigName);

        var missing = ledger.ListDiscardedMatchesMissingCoachStats(sid, now - 3600);
        Assert.Contains(missing, m => m.MatchId == "3700000000000000004");

        // Re-upserting without vault columns must not clobber stored vault metadata.
        ledger.UpsertMatch(MakeMatch("3700000000000000004", "discarded", null, sid: sid, playedAt: now));
        Assert.Equal(fakeVault, ledger.GetMatch("3700000000000000004")!.VaultPath);

        ledger.ClearVaultInfo("3700000000000000004");
        Assert.Empty(ledger.ListVaultedMatches());
        Assert.Equal("discarded", ledger.GetMatch("3700000000000000004")!.Status);
    }

    [Fact]
    public async Task Restore_WhenValidArchiveHasMismatchedSha256_FailsAndCleansTmp()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var original = CreateSampleDemoBytes(4096);
        var demPath = WriteSampleDemo("mismatch.dem", original);
        ledger.UpsertMatch(MakeMatch("3700000000000000005", "kept", demPath));

        var vault = new DemoVaultService(_archiveRoot, ledger);
        var entry = await vault.VaultAsync("3700000000000000005", demPath, 14030, CancellationToken.None);

        // Overwrite expected hash with a wrong valid 64-hex SHA-256.
        ledger.SetVaultInfo("3700000000000000005", entry.VaultPath, new string('0', 64), "mismatch.dem");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            vault.RestoreAsync("3700000000000000005", _restoreDir, CancellationToken.None));

        Assert.True(File.Exists(entry.VaultPath));
        Assert.Empty(Directory.GetFiles(_restoreDir));
    }

    [Fact]
    public async Task Restore_WhenTargetAlreadyExists_RefusesOverwrite()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var original = CreateSampleDemoBytes(2048);
        var demPath = WriteSampleDemo("exists.dem", original);
        ledger.UpsertMatch(MakeMatch("3700000000000000006", "kept", demPath));

        var vault = new DemoVaultService(_archiveRoot, ledger);
        await vault.VaultAsync("3700000000000000006", demPath, 14030, CancellationToken.None);

        var target = Path.Combine(_restoreDir, "exists.dem");
        var sentinel = Encoding.UTF8.GetBytes("DO_NOT_OVERWRITE");
        File.WriteAllBytes(target, sentinel);

        await Assert.ThrowsAsync<IOException>(() =>
            vault.RestoreAsync("3700000000000000006", _restoreDir, CancellationToken.None));
        Assert.Equal(sentinel, File.ReadAllBytes(target));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData(@"foo\bar")]
    [InlineData("foo/bar")]
    [InlineData("bad:name")]
    [InlineData("..")]
    [InlineData("")]
    public async Task Vault_RejectsTraversalMatchId(string badId)
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var demPath = WriteSampleDemo("valid.dem", CreateSampleDemoBytes(512));
        var vault = new DemoVaultService(_archiveRoot, ledger);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            vault.VaultAsync(badId, demPath, 14030, CancellationToken.None));
        Assert.True(File.Exists(demPath));
    }

    [Theory]
    [InlineData("../evil.dem")]
    [InlineData(@"sub\evil.dem")]
    [InlineData("sub/evil.dem")]
    [InlineData("evil..dem")]
    [InlineData("notadem.txt")]
    [InlineData("C:\\abs\\evil.dem")]
    public void SetVaultInfo_RejectsUnsafeOrigName(string badName)
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        ledger.UpsertMatch(MakeMatch("3700000000000000007", "kept", null));
        var fakeVault = Path.Combine(_archiveRoot, "vault", "14030", "3700000000000000007.dem.gz");

        Assert.Throws<ArgumentException>(() =>
            ledger.SetVaultInfo("3700000000000000007", fakeVault, new string('b', 64), badName));
    }

    [Fact]
    public async Task Restore_RejectsVaultPathOutsideVaultDir()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var outside = Path.Combine(_tmpDir, "outside.dem.gz");
        File.WriteAllBytes(outside, [0x1F, 0x8B, 0x08, 0x00]);
        ledger.UpsertMatch(MakeMatch("3700000000000000008", "kept", null));
        ledger.SetVaultInfo("3700000000000000008", outside, new string('c', 64), "outside.dem");

        var vault = new DemoVaultService(_archiveRoot, ledger);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            vault.RestoreAsync("3700000000000000008", _restoreDir, CancellationToken.None));
    }

    [Fact]
    public async Task Vault_LocalDemoWithoutPriorLedgerRow_AndUppercaseSha256_RoundTrips()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var original = CreateSampleDemoBytes(4096);
        var demPath = WriteSampleDemo("local_only.dem", original);
        var vault = new DemoVaultService(_archiveRoot, ledger);

        var entry = await vault.VaultAsync("local_match_01", demPath, 14030, CancellationToken.None);
        Assert.False(File.Exists(demPath));

        // Verify case-insensitive hex hash comparison during restore.
        ledger.SetVaultInfo("local_match_01", entry.VaultPath, entry.Sha256.ToUpperInvariant(), entry.OrigName);
        var restored = await vault.RestoreAsync("local_match_01", _restoreDir, CancellationToken.None);
        Assert.Equal(original, File.ReadAllBytes(restored));
    }

    [Fact]
    public void AppSettings_VaultInsteadOfDelete_DefaultsFalseAndRoundTrips()
    {
        var defaults = new AppSettings();
        Assert.False(defaults.VaultInsteadOfDelete);

        var json = JsonSerializer.Serialize(defaults, CoreJsonContext.Default.AppSettings);
        Assert.Contains("\"vault_instead_of_delete\":false", json);

        defaults.VaultInsteadOfDelete = true;
        var roundTrip = defaults.Clone();
        Assert.True(roundTrip.VaultInsteadOfDelete);
    }

    [Fact]
    public async Task Vault_WhenLedgerReadFailsAfterIndexing_NeverLosesBothCopies()
    {
        var demPath = WriteSampleDemo("ledger-read.dem", CreateSampleDemoBytes());
        using var ledger = new MatchLedgerStore(_dbPath);
        using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // Makes the read that follows SetVaultInfo throw (steamid64 is parsed as ulong).
            cmd.CommandText = """
                CREATE TRIGGER break_read AFTER UPDATE OF vault_path ON matches WHEN NEW.vault_path IS NOT NULL
                BEGIN UPDATE matches SET steamid64 = 'bad' WHERE match_id = NEW.match_id; END;
                """;
            cmd.ExecuteNonQuery();
        }

        var svc = new DemoVaultService(_archiveRoot, ledger);
        await Assert.ThrowsAsync<FormatException>(() => svc.VaultAsync("ledger-read", demPath, 14030));

        Assert.True(File.Exists(demPath), "The raw demo must survive when vaulting fails.");
    }

    [Fact]
    public async Task Vault_WhenRawDeleteFails_RollsBackDbAndArchiveAndPreservesOriginalDemo()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var original = CreateSampleDemoBytes(8192);
        var demPath = WriteSampleDemo("locked_demo.dem", original);
        const string matchId = "3700000000000000010";
        ledger.UpsertMatch(MakeMatch(matchId, "kept", demPath));

        var vault = new DemoVaultService(_archiveRoot, ledger);

        // FileShare.Read lets VaultAsync read & compress the demo, while blocking File.Delete on Windows.
        using (var _ = new FileStream(demPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() =>
                vault.VaultAsync(matchId, demPath, 14030, CancellationToken.None));
        }

        Assert.True(File.Exists(demPath));
        Assert.Equal(original, File.ReadAllBytes(demPath));

        var rec = ledger.GetMatch(matchId);
        Assert.NotNull(rec);
        Assert.Null(rec!.VaultPath);
        Assert.Null(rec.VaultSha256);
        Assert.Null(rec.VaultOrigName);
        Assert.Empty(ledger.ListVaultedMatches());

        var protoDir = Path.Combine(_archiveRoot, "vault", "14030");
        Assert.Empty(Directory.Exists(protoDir) ? Directory.GetFiles(protoDir) : []);
    }

    [Fact]
    public async Task Vault_WhenRevaultSetVaultInfoFails_RestoresPriorArchiveAndPreservesOriginalDemo()
    {
        using var ledger = new MatchLedgerStore(_dbPath);
        var v1 = CreateSampleDemoBytes(4096);
        var demPathV1 = WriteSampleDemo("revault_v1.dem", v1);
        const string matchId = "3700000000000000011";
        ledger.UpsertMatch(MakeMatch(matchId, "kept", demPathV1));

        var vaultOk = new DemoVaultService(_archiveRoot, ledger);
        var entryV1 = await vaultOk.VaultAsync(matchId, demPathV1, 14030, CancellationToken.None);
        var v1ArchiveBytes = File.ReadAllBytes(entryV1.VaultPath);

        // Prepare a distinct second demo to attempt re-vaulting under the same matchId.
        var v2 = CreateSampleDemoBytes(6144);
        v2[100] ^= 0x7F;
        var demPathV2 = WriteSampleDemo("revault_v2.dem", v2);

        var vaultFailDb = new DemoVaultService(_archiveRoot, ledger)
        {
            BeforeSetVaultInfoHook = () => throw new IOException("Simulated DB write failure"),
        };

        await Assert.ThrowsAsync<IOException>(() =>
            vaultFailDb.VaultAsync(matchId, demPathV2, 14030, CancellationToken.None));

        // Prior archive and ledger row must remain intact and restorable; v2 raw demo preserved.
        Assert.True(File.Exists(demPathV2));
        Assert.Equal(v2, File.ReadAllBytes(demPathV2));
        Assert.True(File.Exists(entryV1.VaultPath));
        Assert.Equal(v1ArchiveBytes, File.ReadAllBytes(entryV1.VaultPath));

        var rec = ledger.GetMatch(matchId)!;
        Assert.Equal(entryV1.VaultPath, rec.VaultPath);
        Assert.Equal(entryV1.Sha256, rec.VaultSha256);
        Assert.Equal("revault_v1.dem", rec.VaultOrigName);

        var protoDir = Path.Combine(_archiveRoot, "vault", "14030");
        Assert.Single(Directory.GetFiles(protoDir));

        var restored = await vaultOk.RestoreAsync(matchId, _restoreDir, CancellationToken.None);
        Assert.Equal(v1, File.ReadAllBytes(restored));
    }

    [Fact]
    public void RestoreTempPath_DoesNotEndWithDem()
    {
        var tmp = DemoVaultService.BuildRestoreTempPath(_restoreDir);
        Assert.Equal(_restoreDir, Path.GetDirectoryName(tmp));
        Assert.False(tmp.EndsWith(".dem", StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith(".dem.tmp", tmp, StringComparison.OrdinalIgnoreCase);
    }
}
