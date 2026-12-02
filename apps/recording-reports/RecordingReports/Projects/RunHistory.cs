using System.Text.Json;

namespace RecordingReports.Projects;

/// <summary>
/// How a run ended. <c>Blocked</c> is a failure that passes by itself (a service that can't be reached or refuses
/// this computer right now): nothing for the user to do, so it is not reported as a problem and the analysis is
/// started again by itself. New members go last: history.json stores these as numbers.
/// </summary>
enum RunOutcome { Succeeded, Failed, Cancelled, Blocked }

/// <summary>How the last analysis of a project ended.</summary>
sealed record RunResult(
    RunOutcome Outcome,
    string Message,
    string LogPath,
    DateTime StartedAt,
    DateTime FinishedAt,
    bool GenericReport = false,
    TimeSpan? Total = null,
    Dictionary<string, double>? Languages = null)
{
    /// <summary>The languages of the speech, e.g. "Vietnamese + English"; empty when not known.</summary>
    public string LanguageLabel => RunStatus.DescribeLanguages(Languages);

    /// <summary>Each language's share of the speech, e.g. "Vietnamese 85%, English 15%".</summary>
    public string LanguageShares => RunStatus.DescribeShares(Languages);

    /// <summary>This run alone.</summary>
    public TimeSpan Elapsed => FinishedAt - StartedAt;

    /// <summary>
    /// Processing time of the project's current analysis: this run plus the stopped or failed runs it continued.
    /// Results saved before this was recorded count only their own run.
    /// </summary>
    public TimeSpan TotalElapsed => Total ?? Elapsed;

    /// <summary>A later run continues this one (and adds to its time) instead of starting over.</summary>
    public bool Unfinished => Outcome is RunOutcome.Failed or RunOutcome.Cancelled or RunOutcome.Blocked;
}

/// <summary>
/// The last result per project, kept in history.json in the data folder so a failure or the time an
/// analysis took is still shown after the app restarts.
/// </summary>
sealed class RunHistory
{
    private readonly string _path;
    private readonly Dictionary<string, RunResult> _results;

    public RunHistory(string path)
    {
        _path = path;
        _results = Load(path);
    }

    public RunResult? Get(string projectPath) => _results.GetValueOrDefault(Key(projectPath));

    /// <summary>Records a result and saves the file; a failed save only loses history, never the analysis.</summary>
    public void Set(string projectPath, RunResult result)
    {
        _results[Key(projectPath)] = result;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_results, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static Dictionary<string, RunResult> Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, RunResult>>(File.ReadAllText(path));
                if (loaded != null)
                    return loaded.ToDictionary(kv => kv.Key, kv => Reread(kv.Value), StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return new Dictionary<string, RunResult>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Sentences of the core's failures that pass by themselves. Only for results saved before
    /// <see cref="RunOutcome.Blocked"/> existed; new results come from the core's <c>temporary</c> flag, so nothing
    /// here has to grow with them.
    /// </summary>
    private static readonly string[] TemporaryMessages =
    [
        "firewall refused this computer",
        "could not be reached",
        "kept refusing with 'too many requests'",
    ];

    /// <summary>
    /// A result as it is understood now: a failure recorded before the Blocked outcome existed, that was only an
    /// unavailable service, becomes Blocked, so the analysis is tried again instead of staying a failure for good.
    /// </summary>
    internal static RunResult Reread(RunResult result) =>
        result.Outcome == RunOutcome.Failed
        && TemporaryMessages.Any(m => result.Message.Contains(m, StringComparison.OrdinalIgnoreCase))
            ? result with { Outcome = RunOutcome.Blocked }
            : result;

    private static string Key(string projectPath) => Path.GetFullPath(projectPath).TrimEnd('\\');
}
