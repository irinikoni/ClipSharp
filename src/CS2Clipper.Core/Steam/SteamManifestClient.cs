using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Google.Protobuf;

namespace CS2Clipper.Core.Steam;

public sealed record SteamCdnServer(string Host, string Vhost, string? Type, bool UseHttps, string? AuthQuery);

public sealed record DecodedSteamManifest(
    uint DepotId,
    ulong ManifestId,
    bool FilenamesEncrypted,
    Dictionary<string, ManifestFileMapping> FilesByNormalizedPath);

/// <summary>
/// Full Option 1 runtime client: resolves SteamPipe CDN servers, fetches manifest request codes,
/// downloads + unzips + parses Valve's framed depot manifest envelope (0x71F617D0 / 0x1F4812BE / 0x1B81B817 / 0x32C415AB),
/// decrypts obfuscated filenames if needed, and caches manifests per session for ~1 MB chunk-range fetches.
/// </summary>
public sealed class SteamManifestClient
{
    public const uint PayloadMagic = 0x71F617D0u;
    public const uint MetadataMagic = 0x1F4812BEu;
    public const uint SignatureMagic = 0x1B81B817u;
    public const uint EndOfManifestMagic = 0x32C415ABu;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };
    private readonly SteamSessionManager _session;
    private readonly Dictionary<(uint DepotId, ulong ManifestId), (DecodedSteamManifest Manifest, SteamCdnServer Server)> _manifestCache = new();
    private readonly object _cacheGate = new();
    private List<SteamCdnServer>? _cachedServers;

    public SteamManifestClient(SteamSessionManager session)
    {
        _session = session;
    }

    public async Task<List<SteamCdnServer>> GetCdnServersAsync(uint cellId = 0, int maxServers = 8, CancellationToken ct = default)
    {
        lock (_cacheGate)
        {
            if (_cachedServers is { Count: > 0 })
                return _cachedServers;
        }

        var url = $"https://api.steampowered.com/IContentServerDirectoryService/GetServersForSteamPipe/v1/?cell_id={cellId}&max_servers={Math.Clamp(maxServers, 1, 20)}";
        var json = await Http.GetStringAsync(url, ct);
        using var doc = JsonDocument.Parse(json);
        var list = new List<SteamCdnServer>();

        if (doc.RootElement.TryGetProperty("response", out var resp) &&
            resp.TryGetProperty("servers", out var servers) &&
            servers.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in servers.EnumerateArray())
            {
                var host = s.TryGetProperty("host", out var hEl) ? hEl.GetString() : null;
                var vhost = s.TryGetProperty("vhost", out var vEl) ? vEl.GetString() : host;
                if (string.IsNullOrWhiteSpace(host)) continue;

                var type = s.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                bool https = s.TryGetProperty("https_support", out var hsEl) &&
                             string.Equals(hsEl.GetString(), "mandatory", StringComparison.OrdinalIgnoreCase);
                // Prefer SteamCache / CDN servers with HTTPS or optional HTTPS.
                if (type is "OpenCache" or "LANCache") continue;
                list.Add(new SteamCdnServer(host!, vhost ?? host!, type, https || (s.TryGetProperty("https_support", out var hs2) && hs2.GetString() == "optional"), null));
            }
        }

        lock (_cacheGate) _cachedServers = list;
        return list;
    }

    public async Task<(DecodedSteamManifest Manifest, byte[] DepotKey, SteamCdnServer Server)?> GetManifestAndKeyAsync(
        uint appId,
        uint depotId,
        ulong manifestId,
        string appBranch = "public",
        CancellationToken ct = default)
    {
        var key = await _session.GetDepotDecryptionKeyAsync(depotId, appId, ct);
        if (key == null) return null;

        var servers = await GetCdnServersAsync(ct: ct);
        if (servers.Count == 0) return null;

        lock (_cacheGate)
        {
            if (_manifestCache.TryGetValue((depotId, manifestId), out var cached))
                return (cached.Manifest, key, cached.Server);
        }

        var reqCode = await _session.GetManifestRequestCodeAsync(appId, depotId, manifestId, appBranch, ct);
        if (!reqCode.HasValue || reqCode.Value == 0)
            return null;

        foreach (var srv in servers.Take(4))
        {
            try
            {
                var manifest = await DownloadAndDecodeManifestAsync(srv, depotId, manifestId, reqCode.Value, key, ct);
                lock (_cacheGate) _manifestCache[(depotId, manifestId)] = (manifest, srv);
                return (manifest, key, srv);
            }
            catch { }
        }
        return null;
    }

    public static async Task<DecodedSteamManifest> DownloadAndDecodeManifestAsync(
        SteamCdnServer server,
        uint depotId,
        ulong manifestId,
        ulong manifestRequestCode,
        byte[] depotKey,
        CancellationToken ct = default)
    {
        var scheme = server.UseHttps ? "https" : "http";
        var url = $"{scheme}://{server.Host}/depot/{depotId}/manifest/{manifestId}/5/{manifestRequestCode}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Host = server.Vhost;
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var rawBytes = await resp.Content.ReadAsByteArrayAsync(ct);

        byte[] inner = rawBytes;
        if (rawBytes.Length >= 4 && rawBytes[0] == (byte)'P' && rawBytes[1] == (byte)'K')
        {
            using var ms = new MemoryStream(rawBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault() ?? throw new InvalidDataException("Empty Steam manifest ZIP.");
            using var es = entry.Open();
            using var outMs = new MemoryStream();
            await es.CopyToAsync(outMs, ct);
            inner = outMs.ToArray();
        }

        var (payloadBytes, metadataBytes) = ParseManifestEnvelope(inner);
        bool filenamesEncrypted = IsFilenamesEncrypted(metadataBytes);
        var mappings = SteamChunkRangeFetcher.DecodeContentManifestPayload(payloadBytes);
        var byPath = new Dictionary<string, ManifestFileMapping>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in mappings)
        {
            var path = m.Filename;
            if (filenamesEncrypted && !string.IsNullOrEmpty(path))
            {
                try
                {
                    var enc = Convert.FromBase64String(path);
                    var dec = SteamChunkRangeFetcher.DecryptSteamChunk(enc, depotKey);
                    path = Encoding.UTF8.GetString(dec).TrimEnd('\0').Replace('\\', '/');
                }
                catch { continue; }
            }
            else
            {
                path = path.Replace('\\', '/');
            }
            byPath[path] = m with { Filename = path };
        }

        return new DecodedSteamManifest(depotId, manifestId, filenamesEncrypted, byPath);
    }

    /// <summary>
    /// Extracts the protobuf payload and metadata blocks from Valve's framed depot manifest binary.
    /// </summary>
    public static (byte[] Payload, byte[] Metadata) ParseManifestEnvelope(ReadOnlySpan<byte> data)
    {
        int pos = 0;
        byte[] payload = [];
        byte[] metadata = [];

        while (pos + 4 <= data.Length)
        {
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            if (magic == EndOfManifestMagic)
                break;
            if (pos + 4 > data.Length)
                throw new InvalidDataException($"Truncated manifest section length after magic 0x{magic:X8}.");
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            if (pos + len > data.Length)
                throw new InvalidDataException($"Truncated manifest section body for magic 0x{magic:X8}.");

            var slice = data.Slice(pos, (int)len);
            if (magic == PayloadMagic) payload = slice.ToArray();
            else if (magic == MetadataMagic) metadata = slice.ToArray();
            pos += (int)len;
        }

        if (payload.Length == 0)
            throw new InvalidDataException("Steam manifest did not contain a payload section (0x71F617D0).");

        return (payload, metadata);
    }

    private static bool IsFilenamesEncrypted(ReadOnlySpan<byte> metadataBytes)
    {
        if (metadataBytes.Length == 0) return false;
        var cis = new CodedInputStream(metadataBytes.ToArray());
        uint tag;
        while ((tag = cis.ReadTag()) != 0)
        {
            // ContentManifestMetadata field 7 = filenames_encrypted (bool)
            if (WireFormat.GetTagFieldNumber(tag) == 7)
                return cis.ReadBool();
            cis.SkipLastField();
        }
        return false;
    }

    public static Func<Archive.VpkEntry, CancellationToken, Task<byte[]?>> CreateFallbackFetcher(
        SteamCdnServer server,
        byte[] depotKey,
        DecodedSteamManifest manifest,
        string vpkBasePrefix = "pak01",
        string gameRelativePrefix = "game/csgo")
    {
        return async (entry, ct) =>
        {
            if (entry.ArchiveIndex == Archive.VpkArchive.DirArchiveIndex)
                return null;
            var shardRel = $"{gameRelativePrefix}/{vpkBasePrefix}_{entry.ArchiveIndex:D3}.vpk".Replace('\\', '/');
            if (!manifest.FilesByNormalizedPath.TryGetValue(shardRel, out var shardMapping))
                return null;
            var scheme = server.UseHttps ? "https" : "http";
            var cdnBase = $"{scheme}://{server.Host}";
            return await SteamChunkRangeFetcher.FetchEntryBytesAsync(
                cdnBase, server.AuthQuery, manifest.DepotId, depotKey,
                shardMapping, entry.EntryOffset, entry.EntryLength, ct);
        };
    }
}
