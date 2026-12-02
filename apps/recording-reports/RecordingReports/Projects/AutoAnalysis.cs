namespace RecordingReports.Projects;

/// <summary>
/// Which projects to analyse without being asked: projects created after the option was turned on, never analysed
/// or attempted before, whose media files have stopped changing for <see cref="SettleTime"/> (so a recording that is
/// still being copied in isn't analysed half-way), and that Meeting Recorder has finished. A failed or stopped attempt is not retried automatically.
/// </summary>
/// <remarks>
/// One exception: a run blocked by something temporary (<see cref="RunOutcome.Blocked"/> — a service that can't be
/// reached or refuses this computer right now) is started again by itself every <see cref="RetryTime"/>, for as long
/// as it stays blocked, whether or not automatic analysis is on. It continues where it stopped, so a retry only
/// repeats the part that didn't get through.
/// </remarks>
static class AutoAnalysis
{
    public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(2);

    /// <summary>How long after a blocked run the analysis is tried again.</summary>
    public static readonly TimeSpan RetryTime = TimeSpan.FromMinutes(15);

    public static bool IsCandidate(Project project, AppSettings settings, RunResult? lastResult) =>
        settings.AutoAnalyse
        && settings.AutoAnalyseSinceUtc is { } since
        && project.CreatedUtc >= since
        && project.State == ProjectState.NotAnalysed
        && !settings.IsIgnored(project.Path)
        && project.ReportWrittenUtc == null
        && lastResult == null;

    /// <summary>A candidate whose files are still changing or still being recorded.</summary>
    public static bool IsSettling(Project project, AppSettings settings, RunResult? lastResult, DateTime nowUtc) =>
        IsCandidate(project, settings, lastResult) && !IsSettled(project, nowUtc);

    /// <summary>
    /// Not analysed and waiting for the user: not ignored, and not a new project that starts by itself once its files
    /// stop changing (that one isn't waiting for anybody yet).
    /// </summary>
    public static bool IsWaiting(Project project, AppSettings settings, RunResult? lastResult, DateTime nowUtc) =>
        project.State == ProjectState.NotAnalysed && !settings.IsIgnored(project.Path)
        && !IsSettling(project, settings, lastResult, nowUtc);

    /// <summary>
    /// Waiting for a service that was unavailable: the analysis is started again by itself, so this is not a
    /// problem the user has to act on.
    /// </summary>
    public static bool IsRetrying(Project project, AppSettings settings, RunResult? lastResult) =>
        lastResult is { Outcome: RunOutcome.Blocked }
        && project.State == ProjectState.NotAnalysed
        && !settings.IsIgnored(project.Path);

    /// <summary>When a blocked project is tried again, or null when it isn't waiting for a retry.</summary>
    public static DateTime? NextTryUtc(Project project, AppSettings settings, RunResult? lastResult) =>
        IsRetrying(project, settings, lastResult) ? lastResult!.FinishedAt.ToUniversalTime() + RetryTime : null;

    public static bool ShouldStart(Project project, AppSettings settings, RunResult? lastResult, DateTime nowUtc) =>
        (IsCandidate(project, settings, lastResult) && IsSettled(project, nowUtc))
        || (NextTryUtc(project, settings, lastResult) is { } next && nowUtc >= next && !project.Recording);

    private static bool IsSettled(Project project, DateTime nowUtc) =>
        !project.Recording && nowUtc - project.NewestMediaUtc >= SettleTime;
}
