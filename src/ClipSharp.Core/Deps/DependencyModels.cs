namespace ClipSharp.Core.Deps;

public sealed record DepComponentStatus(bool Installed, string? Path, string InstallDir);

public sealed record DependencyStatus(
    DepComponentStatus Blur,
    DepComponentStatus Ffmpeg,
    DepComponentStatus Hlae,
    DepComponentStatus ReShade,
    bool ReadyBasic,
    bool ReadyFull);

public sealed record InstallPlanItem(string Version, string Url, double SizeMb, string Notes, string? ExpectedSha256 = null);

public sealed record InstallPlan(InstallPlanItem? Blur, InstallPlanItem? Ffmpeg, InstallPlanItem? Hlae = null);

public sealed record InstallProgress(
    bool Running,
    bool Done,
    int Pct,
    string Message,
    string? Error);
