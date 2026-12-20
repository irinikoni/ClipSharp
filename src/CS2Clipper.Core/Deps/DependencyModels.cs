namespace CS2Clipper.Core.Deps;

public sealed record DepComponentStatus(bool Installed, string? Path, string InstallDir);

public sealed record DependencyStatus(
    DepComponentStatus Blur,
    DepComponentStatus Ffmpeg,
    bool ReadyBasic,
    bool ReadyFull);

public sealed record InstallPlanItem(string Version, string Url, double SizeMb, string Notes, string? ExpectedSha256 = null);

public sealed record InstallPlan(InstallPlanItem? Blur, InstallPlanItem? Ffmpeg);

public sealed record InstallProgress(
    bool Running,
    bool Done,
    int Pct,
    string Message,
    string? Error);
