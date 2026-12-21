using System.Globalization;
using Microsoft.Data.Sqlite;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Data;

public sealed record AccountRecord(
    ulong SteamId64,
    uint AccountId,
    string PersonaName,
    string? LastShareCode,
    string UpdatedAtUtc);

public sealed record MatchRecord(
    string MatchId,
    ulong? SteamId64,
    string? ShareCode,
    string Source,
    long? PlayedAtUtc,
    string MapName,
    int? NetworkProtocol,
    string Status,
    int BestScore,
    int BestKills,
    string BestTagsJson,
    string? DemPath,
    string? SummaryJson,
    string? VaultPath = null,
    string? VaultSha256 = null,
    string? VaultOrigName = null);

public sealed record InstalledPackRecord(
    string PackId,
    string AnchorManifestsJson,
    string InstalledAtUtc,
    long ExclusiveBytes);

public sealed class MatchLedgerStore : IDisposable
{
    private readonly string _connString;
    private readonly object _gate = new();

    public string DbPath { get; }

    /// <summary>Upper bound on matches loaded into one coaching report.</summary>
    public const int MaxCoachMatches = 5000;

    public MatchLedgerStore(string? dbPath = null)
    {
        DbPath = dbPath ?? Path.Combine(SteamEnvironment.GetAppDataDir(), "matches.db");
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        _connString = new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        EnsureSchema();
    }

    internal SqliteConnection Open()
    {
        var c = new SqliteConnection(_connString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    private void EnsureSchema()
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS accounts (
                    steamid64 TEXT PRIMARY KEY,
                    accountid INTEGER NOT NULL,
                    persona_name TEXT NOT NULL,
                    last_share_code TEXT,
                    updated_at_utc TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS matches (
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
                CREATE INDEX IF NOT EXISTS idx_matches_status ON matches(status);
                CREATE INDEX IF NOT EXISTS idx_matches_protocol ON matches(network_protocol);
                CREATE TABLE IF NOT EXISTS archive_packs (
                    pack_id TEXT PRIMARY KEY,
                    anchor_manifests_json TEXT NOT NULL,
                    installed_at_utc TEXT NOT NULL,
                    exclusive_bytes INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS player_match_stats (
                    match_id TEXT NOT NULL,
                    steamid64 TEXT NOT NULL,
                    player_name TEXT NOT NULL,
                    map TEXT NOT NULL,
                    played_at_utc INTEGER NOT NULL,
                    rating REAL NOT NULL,
                    stats_json TEXT NOT NULL,
                    PRIMARY KEY (match_id, steamid64)
                );
                CREATE INDEX IF NOT EXISTS idx_pms_sid_ts ON player_match_stats(steamid64, played_at_utc DESC);
                CREATE INDEX IF NOT EXISTS idx_pms_map ON player_match_stats(map);
                """;
            cmd.ExecuteNonQuery();
            EnsureVaultColumns(conn);
        }
        RepairCoachPlayedAt();
    }

    private static void EnsureVaultColumns(SqliteConnection conn)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(matches);";
            using var rd = info.ExecuteReader();
            while (rd.Read())
                existing.Add(rd.GetString(1));
        }

        foreach (var (col, colType) in new[]
        {
            ("vault_path", "TEXT"),
            ("vault_sha256", "TEXT"),
            ("vault_orig_name", "TEXT"),
        })
        {
            if (existing.Contains(col)) continue;
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE matches ADD COLUMN {col} {colType};";
            alter.ExecuteNonQuery();
        }
    }

    private static MatchRecord ReadMatchRecord(SqliteDataReader rd) => new(
        MatchId: rd.GetString(0),
        SteamId64: rd.IsDBNull(1) ? null : ulong.Parse(rd.GetString(1), CultureInfo.InvariantCulture),
        ShareCode: rd.IsDBNull(2) ? null : rd.GetString(2),
        Source: rd.GetString(3),
        PlayedAtUtc: rd.IsDBNull(4) ? null : rd.GetInt64(4),
        MapName: rd.GetString(5),
        NetworkProtocol: rd.IsDBNull(6) ? null : rd.GetInt32(6),
        Status: rd.GetString(7),
        BestScore: rd.GetInt32(8),
        BestKills: rd.GetInt32(9),
        BestTagsJson: rd.GetString(10),
        DemPath: rd.IsDBNull(11) ? null : rd.GetString(11),
        SummaryJson: rd.IsDBNull(12) ? null : rd.GetString(12),
        VaultPath: rd.IsDBNull(13) ? null : rd.GetString(13),
        VaultSha256: rd.IsDBNull(14) ? null : rd.GetString(14),
        VaultOrigName: rd.IsDBNull(15) ? null : rd.GetString(15));

    public static bool IsSafeVaultOrigName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (!string.Equals(name, name.Trim(), StringComparison.Ordinal)) return false;
        if (name is "." or "..") return false;
        if (name.Contains("..", StringComparison.Ordinal)) return false;
        if (name.IndexOfAny(['/', '\\', ':', '\0']) >= 0) return false;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (!string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)) return false;
        return name.EndsWith(".dem", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidSha256Hex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 64) return false;
        foreach (var ch in hex)
        {
            if (!Uri.IsHexDigit(ch)) return false;
        }
        return true;
    }

    /// <summary>
    /// Rows written by local scans used the .dem file mtime as the match date, so archived or
    /// copied demos all showed the copy day. CS2 match/outcome IDs embed the real unix time in
    /// their high bits (id &gt;&gt; 31); rewrite any row whose stored date is more than 12 h off.
    /// </summary>
    private void RepairCoachPlayedAt()
    {
        var fixes = new List<(string MatchId, long Ts)>();
        using var conn = Open();
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = "SELECT DISTINCT match_id, played_at_utc FROM player_match_stats;";
            using var rd = sel.ExecuteReader();
            while (rd.Read())
            {
                var ts = ClipSharp.Core.Demos.DemoAnalyzer.TryGetMatchUnixTime(rd.GetString(0));
                if (ts is { } t && Math.Abs(t - rd.GetInt64(1)) > 12 * 3600)
                    fixes.Add((rd.GetString(0), t));
            }
        }
        if (fixes.Count == 0) return;
        using var tx = conn.BeginTransaction();
        using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE player_match_stats SET played_at_utc = $ts, stats_json = json_set(stats_json, '$.played_at_utc', $ts) WHERE match_id = $mid;";
        var pTs = upd.Parameters.Add("$ts", SqliteType.Integer);
        var pMid = upd.Parameters.Add("$mid", SqliteType.Text);
        foreach (var (mid, ts) in fixes)
        {
            pTs.Value = ts;
            pMid.Value = mid;
            upd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Match IDs that already have persisted coaching stats.</summary>
    public HashSet<string> ListCoachedMatchIds()
    {
        lock (_gate)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT match_id FROM player_match_stats;";
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) set.Add(rd.GetString(0));
            return set;
        }
    }

    /// <summary>
    /// Valve matches whose demo was discarded by triage without coaching stats (e.g. synced before
    /// stats were persisted) and that are recent enough for Valve to still serve the replay.
    /// </summary>
    public List<(string MatchId, string ShareCode)> ListDiscardedMatchesMissingCoachStats(ulong steamId64, long sinceUnix)
    {
        lock (_gate)
        {
            var list = new List<(string, string)>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT m.match_id, m.share_code FROM matches m
                WHERE m.status = 'discarded' AND m.source = 'valve'
                  AND m.share_code IS NOT NULL AND m.share_code <> ''
                  AND (m.steamid64 = $sid OR m.steamid64 IS NULL)
                  AND COALESCE(m.played_at_utc, 0) >= $since
                  AND NOT EXISTS (SELECT 1 FROM player_match_stats p WHERE p.match_id = m.match_id)
                ORDER BY m.played_at_utc DESC;
                """;
            cmd.Parameters.AddWithValue("$sid", steamId64.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$since", sinceUnix);
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) list.Add((rd.GetString(0), rd.GetString(1)));
            return list;
        }
    }

    public void UpsertAccount(ulong steamId64, uint accountId, string persona, string? lastShareCode)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO accounts (steamid64, accountid, persona_name, last_share_code, updated_at_utc)
                VALUES ($sid, $acc, $name, $code, $now)
                ON CONFLICT(steamid64) DO UPDATE SET
                    persona_name = excluded.persona_name,
                    last_share_code = COALESCE(excluded.last_share_code, accounts.last_share_code),
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("$sid", steamId64.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$acc", accountId);
            cmd.Parameters.AddWithValue("$name", persona);
            cmd.Parameters.AddWithValue("$code", (object?)lastShareCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public string? GetLastShareCode(ulong steamId64)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT last_share_code FROM accounts WHERE steamid64 = $sid;";
            cmd.Parameters.AddWithValue("$sid", steamId64.ToString(CultureInfo.InvariantCulture));
            var r = cmd.ExecuteScalar();
            return r is DBNull or null ? null : (string)r;
        }
    }

    /// <summary>True when <paramref name="demPath"/> is a ledger-tracked demo (written only by Auto-Sync triage).</summary>
    public bool IsSyncedDemoPath(string demPath)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM matches WHERE dem_path = $p COLLATE NOCASE LIMIT 1;";
            cmd.Parameters.AddWithValue("$p", Path.GetFullPath(demPath));
            return cmd.ExecuteScalar() != null;
        }
    }

    public bool HasMatch(string matchId)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM matches WHERE match_id = $id LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", matchId);
            return cmd.ExecuteScalar() != null;
        }
    }

    public void UpsertMatch(MatchRecord m)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO matches (
                    match_id, steamid64, share_code, source, played_at_utc, map,
                    network_protocol, status, best_score, best_kills, best_tags, dem_path, summary_json,
                    vault_path, vault_sha256, vault_orig_name
                ) VALUES (
                    $id, $sid, $sc, $src, $ts, $map, $proto, $status, $score, $kills, $tags, $dem, $sum,
                    $vp, $vsha, $vorig
                )
                ON CONFLICT(match_id) DO UPDATE SET
                    status = excluded.status,
                    network_protocol = COALESCE(excluded.network_protocol, matches.network_protocol),
                    best_score = excluded.best_score,
                    best_kills = excluded.best_kills,
                    best_tags = excluded.best_tags,
                    dem_path = excluded.dem_path,
                    summary_json = COALESCE(excluded.summary_json, matches.summary_json),
                    vault_path = COALESCE(excluded.vault_path, matches.vault_path),
                    vault_sha256 = COALESCE(excluded.vault_sha256, matches.vault_sha256),
                    vault_orig_name = COALESCE(excluded.vault_orig_name, matches.vault_orig_name);
                """;
            cmd.Parameters.AddWithValue("$id", m.MatchId);
            cmd.Parameters.AddWithValue("$sid", m.SteamId64.HasValue ? m.SteamId64.Value.ToString(CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$sc", (object?)m.ShareCode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$src", m.Source);
            cmd.Parameters.AddWithValue("$ts", m.PlayedAtUtc.HasValue ? m.PlayedAtUtc.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$map", m.MapName);
            cmd.Parameters.AddWithValue("$proto", m.NetworkProtocol.HasValue ? m.NetworkProtocol.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$status", m.Status);
            cmd.Parameters.AddWithValue("$score", m.BestScore);
            cmd.Parameters.AddWithValue("$kills", m.BestKills);
            cmd.Parameters.AddWithValue("$tags", m.BestTagsJson);
            cmd.Parameters.AddWithValue("$dem", (object?)m.DemPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sum", (object?)m.SummaryJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$vp", (object?)m.VaultPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$vsha", (object?)m.VaultSha256 ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$vorig", (object?)m.VaultOrigName ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public MatchRecord? GetMatch(string matchId)
    {
        if (string.IsNullOrWhiteSpace(matchId)) return null;
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT match_id, steamid64, share_code, source, played_at_utc, map,
                       network_protocol, status, best_score, best_kills, best_tags, dem_path, summary_json,
                       vault_path, vault_sha256, vault_orig_name
                FROM matches
                WHERE match_id = $id
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$id", matchId);
            using var rd = cmd.ExecuteReader();
            return rd.Read() ? ReadMatchRecord(rd) : null;
        }
    }

    public List<MatchRecord> ListMatches(int limit = 200)
    {
        lock (_gate)
        {
            var list = new List<MatchRecord>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT match_id, steamid64, share_code, source, played_at_utc, map,
                       network_protocol, status, best_score, best_kills, best_tags, dem_path, summary_json,
                       vault_path, vault_sha256, vault_orig_name
                FROM matches
                ORDER BY COALESCE(played_at_utc, 0) DESC, match_id DESC
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$lim", limit);
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
                list.Add(ReadMatchRecord(rd));
            return list;
        }
    }

    public void SetVaultInfo(string matchId, string vaultPath, string vaultSha256, string vaultOrigName)
    {
        if (string.IsNullOrWhiteSpace(matchId))
            throw new ArgumentException("Match ID is required.", nameof(matchId));
        if (string.IsNullOrWhiteSpace(vaultPath))
            throw new ArgumentException("Vault path is required.", nameof(vaultPath));
        var sha = vaultSha256?.Trim() ?? "";
        if (!IsValidSha256Hex(sha))
            throw new ArgumentException("Vault SHA-256 must be a 64-character hex string.", nameof(vaultSha256));
        if (!IsSafeVaultOrigName(vaultOrigName))
            throw new ArgumentException($"Unsafe vaulted demo filename: '{vaultOrigName}'.", nameof(vaultOrigName));

        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE matches
                SET vault_path = $vp, vault_sha256 = $vsha, vault_orig_name = $vorig
                WHERE match_id = $id;
                """;
            cmd.Parameters.AddWithValue("$vp", Path.GetFullPath(vaultPath));
            cmd.Parameters.AddWithValue("$vsha", sha.ToLowerInvariant());
            cmd.Parameters.AddWithValue("$vorig", vaultOrigName);
            cmd.Parameters.AddWithValue("$id", matchId);
            if (cmd.ExecuteNonQuery() == 0)
                throw new InvalidOperationException($"Match '{matchId}' does not exist in the ledger.");
        }
    }

    public void ClearVaultInfo(string matchId)
    {
        if (string.IsNullOrWhiteSpace(matchId)) return;
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE matches
                SET vault_path = NULL, vault_sha256 = NULL, vault_orig_name = NULL
                WHERE match_id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", matchId);
            cmd.ExecuteNonQuery();
        }
    }

    public List<MatchRecord> ListVaultedMatches(int limit = 500)
    {
        lock (_gate)
        {
            var list = new List<MatchRecord>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT match_id, steamid64, share_code, source, played_at_utc, map,
                       network_protocol, status, best_score, best_kills, best_tags, dem_path, summary_json,
                       vault_path, vault_sha256, vault_orig_name
                FROM matches
                WHERE vault_path IS NOT NULL AND vault_path <> ''
                ORDER BY COALESCE(played_at_utc, 0) DESC, match_id DESC
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, MaxCoachMatches));
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
                list.Add(ReadMatchRecord(rd));
            return list;
        }
    }

    public void UpdateMatchStatus(string matchId, string status, string? demPath = null)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE matches SET status = $st, dem_path = $dem WHERE match_id = $id;";
            cmd.Parameters.AddWithValue("$st", status);
            cmd.Parameters.AddWithValue("$dem", (object?)demPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", matchId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Rewrites <paramref name="path"/> when it equals or resides inside <paramref name="oldRoot"/>
    /// (case-insensitive, trailing-separator boundary check so sibling prefixes stay untouched).
    /// Returns <see langword="null"/> when unchanged.
    /// </summary>
    public static string? TryRewritePathPrefix(string? path, string oldRoot, string newRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(oldRoot) || string.IsNullOrWhiteSpace(newRoot))
            return null;

        string oldFull;
        string newFull;
        string valFull;
        try
        {
            oldFull = PathSafety.FullPath(oldRoot);
            newFull = PathSafety.FullPath(newRoot);
            if (string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase))
                return null;
            valFull = PathSafety.FullPath(path);
        }
        catch
        {
            return null;
        }

        if (string.Equals(valFull, oldFull, StringComparison.OrdinalIgnoreCase))
            return newFull;

        var oldPrefix = Path.EndsInDirectorySeparator(oldFull)
            ? oldFull
            : oldFull + Path.DirectorySeparatorChar;
        if (!valFull.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var relative = valFull[oldPrefix.Length..];
        var newPrefix = Path.EndsInDirectorySeparator(newFull)
            ? newFull
            : newFull + Path.DirectorySeparatorChar;
        return newPrefix + relative;
    }

    /// <summary>
    /// Atomically rewrites matching <c>dem_path</c> and <c>vault_path</c> prefixes under
    /// <paramref name="oldRoot"/> to <paramref name="newRoot"/> inside a single SQLite transaction.
    /// </summary>
    public int RewritePathPrefix(string oldRoot, string newRoot)
    {
        if (string.IsNullOrWhiteSpace(oldRoot) || string.IsNullOrWhiteSpace(newRoot))
            return 0;
        if (string.Equals(PathSafety.FullPath(oldRoot), PathSafety.FullPath(newRoot), StringComparison.OrdinalIgnoreCase))
            return 0;

        lock (_gate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            var updates = new List<(string MatchId, string? DemPath, string? VaultPath)>();
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = """
                    SELECT match_id, dem_path, vault_path
                    FROM matches
                    WHERE (dem_path IS NOT NULL AND dem_path <> '')
                       OR (vault_path IS NOT NULL AND vault_path <> '');
                    """;
                using var rd = sel.ExecuteReader();
                while (rd.Read())
                {
                    var matchId = rd.GetString(0);
                    var dem = rd.IsDBNull(1) ? null : rd.GetString(1);
                    var vault = rd.IsDBNull(2) ? null : rd.GetString(2);
                    var newDem = TryRewritePathPrefix(dem, oldRoot, newRoot);
                    var newVault = TryRewritePathPrefix(vault, oldRoot, newRoot);
                    if (newDem != null || newVault != null)
                        updates.Add((matchId, newDem ?? dem, newVault ?? vault));
                }
            }

            if (updates.Count > 0)
            {
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE matches SET dem_path = $dem, vault_path = $vp WHERE match_id = $id;";
                var pDem = upd.Parameters.Add("$dem", SqliteType.Text);
                var pVp = upd.Parameters.Add("$vp", SqliteType.Text);
                var pId = upd.Parameters.Add("$id", SqliteType.Text);
                foreach (var (matchId, demPath, vaultPath) in updates)
                {
                    pDem.Value = (object?)demPath ?? DBNull.Value;
                    pVp.Value = (object?)vaultPath ?? DBNull.Value;
                    pId.Value = matchId;
                    upd.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return updates.Count;
        }
    }

    public void RemoveInstalledPack(string packId)
    {
        lock (_gate)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM archive_packs WHERE pack_id = $id;";
            cmd.Parameters.AddWithValue("$id", packId);
            cmd.ExecuteNonQuery();
        }
    }

    public List<InstalledPackRecord> ListInstalledPacks()
    {
        lock (_gate)
        {
            var list = new List<InstalledPackRecord>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT pack_id, anchor_manifests_json, installed_at_utc, exclusive_bytes FROM archive_packs ORDER BY pack_id DESC;";
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
                list.Add(new InstalledPackRecord(rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.GetInt64(3)));
            return list;
        }
    }

    public void UpsertPlayerMatchStats(IEnumerable<ClipSharp.Core.Demos.PlayerMatchStats> rows)
    {
        var list = rows.ToList();
        if (list.Count == 0) return;
        lock (_gate)
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO player_match_stats (match_id, steamid64, player_name, map, played_at_utc, rating, stats_json)
                VALUES ($mid, $sid, $name, $map, $ts, $rating, $json)
                ON CONFLICT(match_id, steamid64) DO UPDATE SET
                    player_name = excluded.player_name,
                    map = excluded.map,
                    played_at_utc = excluded.played_at_utc,
                    rating = excluded.rating,
                    stats_json = excluded.stats_json;
                """;
            var pMid = cmd.Parameters.Add("$mid", SqliteType.Text);
            var pSid = cmd.Parameters.Add("$sid", SqliteType.Text);
            var pName = cmd.Parameters.Add("$name", SqliteType.Text);
            var pMap = cmd.Parameters.Add("$map", SqliteType.Text);
            var pTs = cmd.Parameters.Add("$ts", SqliteType.Integer);
            var pRating = cmd.Parameters.Add("$rating", SqliteType.Real);
            var pJson = cmd.Parameters.Add("$json", SqliteType.Text);

            foreach (var s in list)
            {
                if (s.SteamId64 == 0 || string.IsNullOrWhiteSpace(s.MatchId)) continue;
                pMid.Value = s.MatchId;
                pSid.Value = s.SteamId64.ToString(CultureInfo.InvariantCulture);
                pName.Value = s.PlayerName ?? "";
                pMap.Value = s.Map ?? "unknown";
                pTs.Value = s.PlayedAtUtc;
                pRating.Value = s.Rating;
                pJson.Value = System.Text.Json.JsonSerializer.Serialize(s, ClipSharp.Core.Config.CoreJsonContext.Default.PlayerMatchStats);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<ClipSharp.Core.Demos.PlayerMatchStats> ListPlayerMatchStats(
        ulong steamId64, string? mapFilter = null, int limit = 50, long? fromUnix = null, long? toUnix = null)
    {
        lock (_gate)
        {
            var list = new List<ClipSharp.Core.Demos.PlayerMatchStats>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            var where = "steamid64 = $sid";
            if (!string.IsNullOrWhiteSpace(mapFilter))
            {
                where += " AND LOWER(map) = LOWER($map)";
                cmd.Parameters.AddWithValue("$map", mapFilter.Trim());
            }
            if (fromUnix is { } from)
            {
                where += " AND played_at_utc >= $from";
                cmd.Parameters.AddWithValue("$from", from);
            }
            if (toUnix is { } to)
            {
                where += " AND played_at_utc <= $to";
                cmd.Parameters.AddWithValue("$to", to);
            }
            cmd.CommandText = $"SELECT stats_json FROM player_match_stats WHERE {where} ORDER BY played_at_utc DESC, match_id DESC LIMIT $lim;";
            cmd.Parameters.AddWithValue("$sid", steamId64.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$lim", Math.Clamp(limit, 1, MaxCoachMatches));
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                try
                {
                    var s = System.Text.Json.JsonSerializer.Deserialize(rd.GetString(0), ClipSharp.Core.Config.CoreJsonContext.Default.PlayerMatchStats);
                    if (s != null) list.Add(s);
                }
                catch { }
            }
            return list;
        }
    }

    public List<(ulong SteamId64, string Name, int Matches)> ListCoachedPlayers()
    {
        lock (_gate)
        {
            var list = new List<(ulong, string, int)>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT steamid64, MAX(player_name), COUNT(*) AS cnt
                FROM player_match_stats
                GROUP BY steamid64
                ORDER BY cnt DESC;
                """;
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
            {
                if (ulong.TryParse(rd.GetString(0), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid))
                    list.Add((sid, rd.IsDBNull(1) ? "" : rd.GetString(1), rd.GetInt32(2)));
            }
            return list;
        }
    }

    public void Dispose()
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
    }
}
