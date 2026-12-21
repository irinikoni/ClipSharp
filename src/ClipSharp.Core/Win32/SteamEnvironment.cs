using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ClipSharp.Core.Win32;

public sealed record SteamAccountInfo(
    ulong SteamId64,
    uint AccountId,
    string PersonaName,
    bool MostRecent,
    long Timestamp,
    bool HasCs2Cfg,
    string CfgDir)
{
    /// <summary>Steam login name used only to find DepotDownloader's own saved token.</summary>
    public string? AccountName { get; init; }
}

public sealed record Cs2VideoInfo(
    int Width,
    int Height,
    string AspectLabel,
    string VideoTxtPath,
    bool IsReadOnly,
    string AspectMode = "1",
    bool AspectMismatch = false);

public sealed record Cs2BetaBranch(string Name, int Protocol, string Date);

public sealed record SteamAppState(
    string BetaKey,
    int StateFlags,
    bool Updating,
    long BytesDownloaded,
    long BytesToDownload,
    double ProgressPct,
    string? PatchVersion,
    int? Protocol)
{
    /// <summary>False when the manifest is missing/unreadable; unknown is never ready.</summary>
    public bool IsKnown { get; init; } = true;
}

public static partial class SteamEnvironment
{
    public const ulong SteamId64Base = 76561197960265728UL;

    public static string? FindSteamPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var registryLocations = new (RegistryKey Root, string SubKey, string ValueName)[]
            {
                (Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"),
            };

            foreach (var (root, subKey, valueName) in registryLocations)
            {
                try
                {
                    using var k = root.OpenSubKey(subKey);
                    if (k?.GetValue(valueName) is string val && Directory.Exists(val))
                        return Path.GetFullPath(val);
                }
                catch { }
            }

            string[] winFallbacks =
            [
                @"C:\Program Files (x86)\Steam",
                @"C:\Program Files\Steam",
            ];
            foreach (var cand in winFallbacks)
                if (Directory.Exists(cand))
                    return cand;

            return null;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            string[] linuxFallbacks =
            [
                Path.Combine(home, ".local", "share", "Steam"),
                Path.Combine(home, ".steam", "steam"),
                Path.Combine(home, ".steam", "root"),
                Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
            ];
            foreach (var cand in linuxFallbacks)
                if (Directory.Exists(cand))
                    return Path.GetFullPath(cand);
        }

        return null;
    }

    public static string? FindCsgoDir(string? steamPath, string? overrideDir = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            // Canonicalize the pick: a CS2 root, a game folder, or a game/csgo folder all
            // resolve to the real game/csgo directory (validated by game/bin/win64/cs2.exe).
            // An unrecognized pick is never returned as though it were csgo; detection then
            // falls through to the Steam library candidates below.
            var resolved = PathSafety.ResolveCs2CsgoDir(overrideDir);
            if (resolved != null)
                return resolved;
        }

        if (string.IsNullOrEmpty(steamPath))
            return null;

        var candidates = new List<string>
        {
            Path.Combine(steamPath, "steamapps", "common", "Counter-Strike Global Offensive", "game", "csgo"),
        };

        var libVdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(libVdf))
        {
            var txt = File.ReadAllText(libVdf);
            foreach (Match m in PathVdfRegex().Matches(txt))
            {
                var lib = m.Groups[1].Value.Replace(@"\\", Path.DirectorySeparatorChar.ToString());
                candidates.Add(Path.Combine(lib, "steamapps", "common", "Counter-Strike Global Offensive", "game", "csgo"));
            }
        }

        foreach (var c in candidates)
        {
            var resolved = PathSafety.ResolveCs2CsgoDir(c);
            if (resolved != null)
                return resolved;
        }

        return null;
    }

    public static List<SteamAccountInfo> DetectSteamAccounts(string? steamPath)
    {
        var list = new List<SteamAccountInfo>();
        if (string.IsNullOrEmpty(steamPath))
            return list;

        var vdf = Path.Combine(steamPath, "config", "loginusers.vdf");
        if (!File.Exists(vdf))
            return list;

        var txt = File.ReadAllText(vdf);
        foreach (Match m in LoginUserBlockRegex().Matches(txt))
        {
            if (!ulong.TryParse(m.Groups[1].Value, out var sid64) || sid64 <= SteamId64Base)
                continue;

            var body = m.Groups[2].Value;
            var accId = (uint)(sid64 - SteamId64Base);
            var persona = PersonaRegex().Match(body) is { Success: true } pm ? pm.Groups[1].Value : accId.ToString(CultureInfo.InvariantCulture);
            var accountName = AccountNameRegex().Match(body) is { Success: true } am ? am.Groups[1].Value.Trim() : null;
            var ts = TimestampRegex().Match(body) is { Success: true } tm && long.TryParse(tm.Groups[1].Value, out var tv) ? tv : 0;
            var mostRecent = MostRecentRegex().IsMatch(body);
            var cfgDir = Path.Combine(steamPath, "userdata", accId.ToString(CultureInfo.InvariantCulture), "730", "local", "cfg");
            var hasCfg = File.Exists(Path.Combine(cfgDir, "cs2_video.txt"));

            list.Add(new SteamAccountInfo(sid64, accId, persona, mostRecent, ts, hasCfg, cfgDir)
            {
                AccountName = string.IsNullOrWhiteSpace(accountName) ? null : accountName,
            });
        }

        return list
            .OrderByDescending(a => a.MostRecent)
            .ThenByDescending(a => a.HasCs2Cfg)
            .ThenByDescending(a => a.Timestamp)
            .ToList();
    }

    public static string? FindActiveCs2CfgDir(string? steamPath, ulong? preferredSteamId64 = null)
    {
        var accounts = DetectSteamAccounts(steamPath);
        if (preferredSteamId64.HasValue)
        {
            var match = accounts.FirstOrDefault(a => a.SteamId64 == preferredSteamId64.Value && a.HasCs2Cfg);
            if (match != null) return match.CfgDir;
        }
        return accounts.FirstOrDefault(a => a.HasCs2Cfg)?.CfgDir
               ?? accounts.FirstOrDefault()?.CfgDir;
    }

    public static string AspectRatioModeForRes(int width, int height)
    {
        if (width <= 0 || height <= 0) return "1";
        double ratio = (double)width / height;
        if (ratio <= 1.45) return "0"; // 4:3 / 5:4 stretched
        if (ratio <= 1.66) return "2"; // 16:10
        return "1"; // 16:9
    }

    public static Cs2VideoInfo ReadCs2VideoInfo(string? cfgDir)
    {
        var videoPath = string.IsNullOrEmpty(cfgDir) ? "" : Path.Combine(cfgDir, "cs2_video.txt");
        int w = 1280, h = 1024;
        bool isRo = false;
        string rawMode = "";

        if (!string.IsNullOrEmpty(videoPath) && File.Exists(videoPath))
        {
            isRo = (File.GetAttributes(videoPath) & FileAttributes.ReadOnly) != 0;
            var txt = File.ReadAllText(videoPath);
            if (DefaultResRegex().Match(txt) is { Success: true } mw && int.TryParse(mw.Groups[1].Value, out var pw))
                w = pw;
            if (DefaultResHeightRegex().Match(txt) is { Success: true } mh && int.TryParse(mh.Groups[1].Value, out var ph))
                h = ph;
            if (AspectModeRegex().Match(txt) is { Success: true } ma)
                rawMode = ma.Groups[1].Value.Trim();
        }

        var ratio = h > 0 ? (double)w / h : 1.777;
        var aspect = ratio switch
        {
            >= 1.7 => "16:9",
            >= 1.5 => "16:10",
            >= 1.3 => "4:3",
            _ => "5:4",
        };
        var expectedMode = AspectRatioModeForRes(w, h);
        bool mismatch = !string.IsNullOrEmpty(rawMode) && rawMode != expectedMode;
        return new Cs2VideoInfo(w, h, aspect, videoPath, isRo, string.IsNullOrEmpty(rawMode) ? expectedMode : rawMode, mismatch);
    }

    public static string? ReadPatchVersion(string? csgoDir)
    {
        if (string.IsNullOrEmpty(csgoDir)) return null;
        var inf = Path.Combine(csgoDir, "steam.inf");
        if (!File.Exists(inf)) return null;
        var txt = File.ReadAllText(inf);
        var m = PatchVersionRegex().Match(txt);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    public static string? ReadVersionDate(string? csgoDir)
    {
        if (string.IsNullOrEmpty(csgoDir)) return null;
        var inf = Path.Combine(csgoDir, "steam.inf");
        if (!File.Exists(inf)) return null;
        var txt = File.ReadAllText(inf);
        var m = VersionDateRegex().Match(txt);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    public static bool SupportsPlaydemoRange(string? csgoDir)
    {
        if (string.IsNullOrEmpty(csgoDir)) return true;
        var engine2 = Path.GetFullPath(Path.Combine(csgoDir, "..", "bin", "win64", "engine2.dll"));
        if (!File.Exists(engine2)) return true;

        ReadOnlySpan<byte> needle = "start="u8;
        const int chunkSize = 1024 * 1024;
        const int overlap = 16;
        var buf = new byte[chunkSize + overlap];
        try
        {
            using var fs = new FileStream(engine2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int carry = 0;
            while (true)
            {
                int read = fs.Read(buf, carry, chunkSize);
                if (read <= 0) return false;
                int total = carry + read;
                if (buf.AsSpan(0, total).IndexOf(needle) >= 0)
                    return true;
                if (total >= overlap)
                {
                    Buffer.BlockCopy(buf, total - overlap, buf, 0, overlap);
                    carry = overlap;
                }
                else
                {
                    carry = total;
                }
            }
        }
        catch { return true; }
    }

    private const uint Cs2AppId = 730;
    private const int MaxAppInfoSpanBytes = 32 * 1024 * 1024;

    private sealed record AppInfoCacheEntry(long Length, long LastWriteTimeUtcTicks, List<Cs2BetaBranch> Branches);

    // Per-file parse cache keyed by path and validated against length + last-write time, so the
    // ~400ms status polls never re-read the ~12 MB of appcache shard files. All access is locked;
    // entries are immutable once stored and stale/mismatched entries are replaced on next read.
    private static readonly object AppInfoCacheGate = new();
    private static readonly Dictionary<string, AppInfoCacheEntry> AppInfoCache = new(StringComparer.OrdinalIgnoreCase);

    public static List<Cs2BetaBranch> DetectCs2BetaBranches(string? steamPath)
    {
        var byName = new Dictionary<string, Cs2BetaBranch>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(steamPath)) return [];

        var candidates = new List<string>();
        var single = Path.Combine(steamPath, "appcache", "appinfo.vdf");
        if (File.Exists(single)) candidates.Add(single);

        var shardedDir = Path.Combine(steamPath, "appcache", "appinfo");
        if (Directory.Exists(shardedDir))
            candidates.AddRange(Directory.EnumerateFiles(shardedDir, "appinfo_*.vdf"));

        // Thread-safe invalidation: drop cache entries for files that no longer exist.
        lock (AppInfoCacheGate)
        {
            if (AppInfoCache.Count > 0)
            {
                var live = new HashSet<string>(candidates, StringComparer.OrdinalIgnoreCase);
                foreach (var stale in AppInfoCache.Keys.Where(k => !live.Contains(k)).ToList())
                    AppInfoCache.Remove(stale);
            }
        }

        foreach (var fp in candidates)
        {
            List<Cs2BetaBranch>? branches = null;
            try
            {
                var fi = new FileInfo(fp);
                if (!fi.Exists) continue;
                var length = fi.Length;
                var writeTicks = fi.LastWriteTimeUtc.Ticks;

                lock (AppInfoCacheGate)
                {
                    if (AppInfoCache.TryGetValue(fp, out var cached) &&
                        cached.Length == length && cached.LastWriteTimeUtcTicks == writeTicks)
                        branches = cached.Branches;
                }

                if (branches == null)
                {
                    branches = ParseAppInfoFileForCs2Branches(fp);
                    lock (AppInfoCacheGate)
                        AppInfoCache[fp] = new AppInfoCacheEntry(length, writeTicks, branches);
                }
            }
            catch { /* unreadable/locked file: skip it */ }

            if (branches == null) continue;
            foreach (var b in branches)
            {
                if (!byName.TryGetValue(b.Name, out var existing) ||
                    (string.IsNullOrEmpty(existing.Date) && !string.IsNullOrEmpty(b.Date)))
                    byName[b.Name] = b;
            }
        }

        return byName.Values.OrderByDescending(b => b.Protocol).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsAppInfoMagic(uint magic) =>
        magic == 0x06564424u || ((magic >> 8) == 0x075644u && (magic & 0xFF) is >= 0x25 and <= 0x2A);

    /// <summary>
    /// Extracts CS2 (app 730) beta branches from one appcache appinfo file. Binary appinfo files
    /// (legacy single-file v36-v41 and sharded v42) are walked structurally and only app 730's own
    /// record bytes are scanned, so other games' records and the shared string table can never
    /// contribute version strings. Plain-text files (no binary magic, e.g. test fixtures) fall
    /// back to the legacy whole-file scan gated on CS2 markers.
    /// </summary>
    private static List<Cs2BetaBranch> ParseAppInfoFileForCs2Branches(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        uint magic = 0;
        if (fs.Length >= 4)
        {
            fs.Position = 0;
            Span<byte> hdr = stackalloc byte[4];
            if (fs.Read(hdr) == 4)
                magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hdr);
        }

        if (!IsAppInfoMagic(magic))
            return ParseTextAppInfoFallback(path);

        return (magic & 0xFF) == 0x2A
            ? ParseShardedAppInfoForCs2(fs)
            : ParseLegacyAppInfoForCs2(fs, magic & 0xFF);
    }

    /// <summary>Legacy single-file appinfo.vdf (v36-v41): walk app entries via their size field.</summary>
    private static List<Cs2BetaBranch> ParseLegacyAppInfoForCs2(FileStream fs, uint version)
    {
        var branches = new List<Cs2BetaBranch>();
        using var reader = new BinaryReader(fs, System.Text.Encoding.ASCII, leaveOpen: true);

        fs.Position = 4; // magic already consumed
        reader.ReadUInt32(); // universe
        if (version >= 0x29)
            reader.ReadInt64(); // v41 string-table offset; the shared string table is never scanned

        while (fs.Position + 8 <= fs.Length)
        {
            var appId = reader.ReadUInt32();
            if (appId == 0) break; // file footer
            var size = reader.ReadUInt32(); // bytes until end of this app's binary VDF
            var end = fs.Position + size;
            if (end > fs.Length) break; // corrupt/truncated entry

            if (appId == Cs2AppId)
                branches.AddRange(ExtractCs2BranchesFromText(ReadSpanAsAscii(fs, fs.Position, size)));

            fs.Position = end;
        }
        return branches;
    }

    /// <summary>Sharded appcache\appinfo\appinfo_XX.vdf (v42): walk the index, read only app 730's data span.</summary>
    private static List<Cs2BetaBranch> ParseShardedAppInfoForCs2(FileStream fs)
    {
        var branches = new List<Cs2BetaBranch>();
        using var reader = new BinaryReader(fs, System.Text.Encoding.ASCII, leaveOpen: true);

        fs.Position = 4; // magic already consumed
        reader.ReadUInt32(); // universe
        reader.ReadUInt32(); // shard index
        reader.ReadUInt32(); // shard count
        var appCount = reader.ReadUInt32();
        var indexSize = reader.ReadUInt32();
        reader.ReadUInt32(); // string count
        var stringTableSize = reader.ReadUInt32();
        reader.ReadUInt32(); // data size
        reader.ReadUInt32(); // index crc
        reader.ReadUInt32(); // header crc

        var indexStart = fs.Position;
        var indexEnd = indexStart + indexSize;
        var dataStart = indexEnd + stringTableSize;
        if (indexEnd > fs.Length || dataStart > fs.Length)
            return branches; // corrupt header

        var maxEntries = (int)Math.Min((long)appCount, (indexEnd - indexStart) / 16);
        for (var i = 0; i < maxEntries; i++)
        {
            if (fs.Position + 16 > indexEnd) break;
            var appId = reader.ReadUInt32();
            var dataOffset = reader.ReadUInt32();
            var dataSize = reader.ReadUInt32();
            var summarySize = reader.ReadUInt32();
            var nextEntry = fs.Position + summarySize;

            if (appId == Cs2AppId)
            {
                var spanStart = dataStart + dataOffset;
                if (spanStart < fs.Length && dataSize > 0)
                    branches.AddRange(ExtractCs2BranchesFromText(ReadSpanAsAscii(fs, spanStart, dataSize)));
            }

            if (nextEntry <= fs.Position || nextEntry > indexEnd) break; // corrupt entry
            fs.Position = nextEntry;
        }
        return branches;
    }

    private static string ReadSpanAsAscii(FileStream fs, long offset, long count)
    {
        var available = fs.Length - offset;
        if (available <= 0 || count <= 0) return "";
        var n = (int)Math.Min(Math.Min(count, available), MaxAppInfoSpanBytes);
        var buf = new byte[n];
        fs.Position = offset;
        var read = 0;
        while (read < n)
        {
            var r = fs.Read(buf, read, n - read);
            if (r <= 0) break;
            read += r;
        }
        return System.Text.Encoding.ASCII.GetString(buf, 0, read);
    }

    private static List<Cs2BetaBranch> ParseTextAppInfoFallback(string path)
    {
        // No binary appinfo magic (plain-text fixture): cap size so a corrupt file cannot OOM,
        // and gate on CS2 markers so unrelated text files are ignored.
        if (new FileInfo(path).Length > 16L * 1024 * 1024)
            return [];
        var ascii = System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(path));
        if (!ascii.Contains("Counter-Strike 2", StringComparison.Ordinal) &&
            !ascii.Contains("2347770", StringComparison.Ordinal))
            return [];
        return ExtractCs2BranchesFromText(ascii);
    }

    private static List<Cs2BetaBranch> ExtractCs2BranchesFromText(string ascii)
    {
        var byName = new Dictionary<string, Cs2BetaBranch>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in BetaVersionRegex().Matches(ascii))
        {
            var ver = m.Groups[1].Value;
            var proto = PatchVersionToProtocol(ver);
            if (!proto.HasValue) continue;

            int winStart = m.Index + m.Length;
            int winLen = Math.Min(40, ascii.Length - winStart);
            string date = "";
            if (winLen > 0)
            {
                var slice = ascii.Substring(winStart, winLen);
                var dm = BetaDateRegex().Match(slice);
                if (dm.Success) date = dm.Groups[1].Value;
            }

            if (!byName.TryGetValue(ver, out var existing) || (string.IsNullOrEmpty(existing.Date) && !string.IsNullOrEmpty(date)))
                byName[ver] = new Cs2BetaBranch(ver, proto.Value, date);
        }
        return byName.Values.ToList();
    }

    public static string? FindAppManifest730(string? csgoDir, string? steamPath)
    {
        if (!string.IsNullOrEmpty(csgoDir))
        {
            bool underSteamAppsCommon = csgoDir.Contains(@"steamapps\common\", StringComparison.OrdinalIgnoreCase) ||
                                        csgoDir.Contains("steamapps/common/", StringComparison.OrdinalIgnoreCase);
            try
            {
                var cand = Path.GetFullPath(Path.Combine(csgoDir, "..", "..", "..", "..", "appmanifest_730.acf"));
                if (File.Exists(cand)) return cand;
            }
            catch { }
            if (underSteamAppsCommon) return null;
        }
        if (!string.IsNullOrEmpty(steamPath))
        {
            var cand = Path.Combine(steamPath, "steamapps", "appmanifest_730.acf");
            if (File.Exists(cand)) return cand;
        }
        return null;
    }

    public static SteamAppState ReadSteamAppState(string? csgoDir, string? steamPath)
    {
        var patch = ReadPatchVersion(csgoDir);
        var proto = PatchVersionToProtocol(patch);
        var acf = FindAppManifest730(csgoDir, steamPath);
        if (string.IsNullOrEmpty(acf) || !File.Exists(acf))
            // Missing state is deliberately busy/unknown, never public and idle.
            return new SteamAppState("", 0, true, 0, 0, 0.0, patch, proto) { IsKnown = false };

        try
        {
            var txt = File.ReadAllText(acf);
            var betaKey = BetaKeyRegex().Match(txt) is { Success: true } bm ? bm.Groups[1].Value.Trim() : "";
            if (betaKey.Equals("public", StringComparison.OrdinalIgnoreCase) ||
                betaKey.Equals("none", StringComparison.OrdinalIgnoreCase))
                betaKey = "";

            var sfMatch = StateFlagsRegex().Match(txt);
            if (!sfMatch.Success || !int.TryParse(sfMatch.Groups[1].Value, out var stateFlags))
                return new SteamAppState(betaKey, 0, true, 0, 0, 0.0, patch, proto) { IsKnown = false };

            long dlDone = BytesDownloadedRegex().Match(txt) is { Success: true } dm && long.TryParse(dm.Groups[1].Value, out var dd) ? dd : 0;
            long dlTotal = BytesToDownloadRegex().Match(txt) is { Success: true } tm && long.TryParse(tm.Groups[1].Value, out var dt) ? dt : 0;
            bool updating = stateFlags != 4;
            double pct = dlTotal > 0 ? Math.Round(Math.Clamp(100.0 * dlDone / dlTotal, 0.0, 100.0), 1) : (updating ? 0.0 : 100.0);

            return new SteamAppState(betaKey, stateFlags, updating, dlDone, dlTotal, pct, patch, proto);
        }
        catch
        {
            return new SteamAppState("", 0, true, 0, 0, 0.0, patch, proto) { IsKnown = false };
        }
    }

    public static int? PatchVersionToProtocol(string? patchVersion)
    {
        // Valve CS2 PatchVersion "1.42.0.2" maps to network_protocol ~14202.
        if (string.IsNullOrWhiteSpace(patchVersion)) return null;
        var parts = patchVersion.Trim().Split('.');
        if (parts.Length != 4) return null;
        if (!int.TryParse(parts[0], out var a) ||
            !int.TryParse(parts[1], out var b) ||
            !int.TryParse(parts[2], out var c) ||
            !int.TryParse(parts[3], out var d))
            return null;
        if (a < 0 || b < 0 || b > 99 || c < 0 || c > 9 || d < 0 || d > 9)
            return null;
        return a * 10000 + b * 100 + c * 10 + d;
    }

    public static bool IsProcessRunning(string exeNameNoExt) =>
        System.Diagnostics.Process.GetProcessesByName(exeNameNoExt).Length > 0;

    public static bool IsCs2Running() => IsProcessRunning("cs2");

    public static int[] GetCs2ProcessIds()
    {
        try { return System.Diagnostics.Process.GetProcessesByName("cs2").Select(p => p.Id).ToArray(); }
        catch { return []; }
    }
    public static bool IsSteamRunning() => IsProcessRunning("steam");

    public static async Task CloseCs2Async(CancellationToken ct = default)
    {
        foreach (var proc in System.Diagnostics.Process.GetProcessesByName("cs2"))
        {
            try
            {
                proc.CloseMainWindow();
            }
            catch { }
        }

        for (int i = 0; i < 16; i++)
        {
            if (!IsCs2Running()) return;
            await Task.Delay(500, ct);
        }

        foreach (var proc in System.Diagnostics.Process.GetProcessesByName("cs2"))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
        await Task.Delay(1000, ct);
    }

    public static List<string> ListLocalReplays(string? csgoDir, int limit = 60)
    {
        if (string.IsNullOrEmpty(csgoDir)) return [];
        var dir = Path.Combine(csgoDir, "replays");
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir, "*.dem", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .Take(limit)
            .Select(fi => fi.FullName)
            .ToList();
    }

    public static string GetAppDataDir() => GetAppDataDir(create: true);

    public static string GetAppDataDir(bool create)
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return ResolveAppDataDir(localApp, create);
    }

    internal static string ResolveAppDataDir(string localApp, bool create)
    {
        var dir = Path.Combine(localApp, "ClipSharp");
        var legacy = Path.Combine(localApp, "CS2Clipper");
        if (!File.Exists(Path.Combine(dir, "matches.db")) && !File.Exists(Path.Combine(dir, "settings.json")) &&
            (File.Exists(Path.Combine(legacy, "matches.db")) || File.Exists(Path.Combine(legacy, "settings.json"))))
        {
            return legacy;
        }
        if (create)
            Directory.CreateDirectory(dir);
        return dir;
    }

    public static List<string> DetectGpuNames()
    {
        var names = new List<string>();
        if (!OperatingSystem.IsWindows())
            return names;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (k == null) return names;
            foreach (var sub in k.GetSubKeyNames())
            {
                if (!sub.All(char.IsDigit)) continue;
                using var sk = k.OpenSubKey(sub);
                if (sk?.GetValue("DriverDesc") is string desc && !string.IsNullOrWhiteSpace(desc))
                    names.Add(desc.Trim());
            }
        }
        catch { }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    [GeneratedRegex(@"""path""\s+""([^""]+)""")]
    private static partial Regex PathVdfRegex();

    [GeneratedRegex(@"""(7656119\d+)""\s*\{([^}]*)\}", RegexOptions.Singleline)]
    private static partial Regex LoginUserBlockRegex();

    [GeneratedRegex(@"""PersonaName""\s+""([^""]*)""")]
    private static partial Regex PersonaRegex();

    [GeneratedRegex(@"""AccountName""\s+""([^""]*)""")]
    private static partial Regex AccountNameRegex();

    [GeneratedRegex(@"""timestamp""\s+""(\d+)""")]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"""MostRecent""\s+""1""")]
    private static partial Regex MostRecentRegex();

    [GeneratedRegex(@"""setting\.defaultres""\s+""(\d+)""")]
    private static partial Regex DefaultResRegex();

    [GeneratedRegex(@"""setting\.defaultresheight""\s+""(\d+)""")]
    private static partial Regex DefaultResHeightRegex();

    [GeneratedRegex(@"PatchVersion\s*=\s*([0-9.]+)")]
    private static partial Regex PatchVersionRegex();

    [GeneratedRegex(@"VersionDate\s*=\s*([^\r\n]+)")]
    private static partial Regex VersionDateRegex();

    [GeneratedRegex(@"""setting\.aspectratiomode""\s+""(\d+)""")]
    private static partial Regex AspectModeRegex();

    [GeneratedRegex(@"(?<![0-9.])(1\.[4-9]\d\.\d+\.\d+)(?![0-9.])")]
    private static partial Regex BetaVersionRegex();

    [GeneratedRegex(@"^\s*\((\d{1,2}-[A-Za-z]{3}-\d{4})\)")]
    private static partial Regex BetaDateRegex();

    [GeneratedRegex(@"""BetaKey""\s+""([^""]*)""")]
    private static partial Regex BetaKeyRegex();

    [GeneratedRegex(@"""StateFlags""\s+""(\d+)""")]
    private static partial Regex StateFlagsRegex();

    [GeneratedRegex(@"""BytesDownloaded""\s+""(\d+)""")]
    private static partial Regex BytesDownloadedRegex();

    [GeneratedRegex(@"""BytesToDownload""\s+""(\d+)""")]
    private static partial Regex BytesToDownloadRegex();
}
