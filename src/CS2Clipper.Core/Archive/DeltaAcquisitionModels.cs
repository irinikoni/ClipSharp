namespace CS2Clipper.Core.Archive;

public sealed record DepotManifestDescriptor(uint DepotId, ulong ManifestId);

public sealed record DepotManifestFile(
    string RelativePath,
    long Size,
    string Sha1Hex,
    int Flags,
    uint DepotId,
    ulong ManifestId);

public sealed class DepotManifestSet
{
    public required IReadOnlyList<DepotManifestDescriptor> Depots { get; init; }
    public required IReadOnlyList<DepotManifestFile> Files { get; init; }
}

public enum DeltaReuseKind
{
    Download,
    Copy,
    Hardlink,
}

public sealed record DeltaPlannedFile(
    DepotManifestFile ManifestFile,
    DeltaReuseKind ReuseKind,
    string? BaseSourcePath,
    bool IsUnchanged);

public sealed class DeltaAcquisitionPlan
{
    public required string BranchName { get; init; }
    public required int TargetProtocol { get; init; }
    public required IReadOnlyList<DepotManifestDescriptor> Depots { get; init; }
    public required IReadOnlyList<DeltaPlannedFile> Files { get; init; }
    public string? BasePackId { get; init; }
    public int? BaseProtocol { get; init; }
    public string? BaseRoot { get; init; }
    public long TargetDataBytes { get; init; }
    public long ReusedBytes { get; init; }
    /// <summary>Exact matches copied from the optional live fallback; never hardlinked.</summary>
    public long FallbackReusedBytes { get; init; }
    public long HardlinkBytes { get; init; }
    public long ChangedBytes { get; init; }
    public long MissingBytes { get; init; }
    public long LocalCopyBytes { get; init; }
    public long ChangedDataBytes => SaturatingSum(ChangedBytes, MissingBytes);
    public long AdditionalDiskBytes => SaturatingSum(LocalCopyBytes, MissingBytes);
    public int UnchangedFileCount => Files.Count(f => f.IsUnchanged);
    public int ChangedFileCount => Files.Count(f => !f.IsUnchanged && f.ReuseKind == DeltaReuseKind.Copy);
    public int MissingFileCount => Files.Count(f => f.ReuseKind == DeltaReuseKind.Download);

    private static long SaturatingSum(long a, long b)
    {
        try { return checked(a + b); }
        catch (OverflowException) { return long.MaxValue; }
    }
}

public sealed record DepotBackendProgress(
    string Message,
    int? Percent = null,
    string? QrAscii = null);

public sealed record DepotDownloadResult(
    long? CompressedBytesDownloaded,
    long? UncompressedBytesDownloaded,
    IReadOnlyList<string> OutputLines);

public interface IDepotDeltaBackend
{
    Task<DepotManifestSet> FetchManifestsAsync(
        string branchName,
        string manifestDirectory,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct);

    Task<DepotDownloadResult> DownloadAsync(
        DepotManifestSet manifests,
        string branchName,
        string installDirectory,
        string fileListPath,
        IProgress<DepotBackendProgress> progress,
        CancellationToken ct);
}

public sealed class DepotAuthenticationException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

/// <summary>The Steam login worked, but the account cannot supply every required depot.</summary>
public sealed class DepotAccessException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
