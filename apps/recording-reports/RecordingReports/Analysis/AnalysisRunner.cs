using System.Diagnostics;
using System.Text.Json;

namespace RecordingReports.Analysis;

/// <summary>The analysis in progress.</summary>
/// <param name="before">Processing time of the stopped or failed runs this one continues.</param>
sealed class ActiveRun(string projectPath, string name, string logPath, TimeSpan before = default)
{
    public string ProjectPath { get; } = projectPath;
    public string Name { get; } = name;
    public string LogPath { get; } = logPath;
    public DateTime StartedAt { get; } = DateTime.Now;
    public string? Stage { get; set; }
    public double? Percent { get; set; }
    public string? Activity { get; set; }
    public string? FinalMessage { get; set; }

    /// <summary>The failure passes by itself (a service that can't be reached), so the analysis is tried again later.</summary>
    public bool FinalMessageTemporary { get; set; }

    public bool GenericReport { get; set; }
    public Dictionary<string, double>? Languages { get; set; }
    public bool Cancelled { get; set; }
    public bool Fresh { get; init; }

    /// <summary>The resource level chosen for this project; null = the one in Config.</summary>
    public ResourceLevel? LevelOverride { get; set; }

    /// <summary>The resource level in force.</summary>
    public ResourceLevel Level { get; set; }

    /// <summary>E.g. "Transcribing audio… 45%".</summary>
    public string Status => RunStatus.Describe(Stage, Percent, Activity);

    public TimeSpan Elapsed => DateTime.Now - StartedAt;

    public TimeSpan Before { get; } = before;

    /// <summary>Processing time of the project's analysis so far, including the runs this one continues.</summary>
    public TimeSpan TotalElapsed => Before + Elapsed;
}

/// <summary>
/// Runs analyses one at a time (transcription already uses every CPU core) by starting the Python core as a
/// hidden child process and following its JSON progress. The core and the processes it starts run in a job object
/// that limits their share of the CPU and their priority (<see cref="ResourceLevel"/>), changeable while they run. The full output goes to one log file per run from the
/// first line on, ending with the core's performance summary. Every event is raised on the UI thread.
/// </summary>
sealed class AnalysisRunner : IDisposable
{
    private readonly SynchronizationContext _ui;
    private readonly Func<CoreConfig?> _core;
    private readonly Func<IEnumerable<string>> _options;
    private readonly RunHistory _history;
    private readonly Func<string, string> _displayName;
    private readonly List<QueueItem> _queue = [];
    private readonly string? _pendingPath;
    private readonly Func<ResourceLevel> _defaultLevel;
    private Process? _process;
    private ResourceJob? _job;
    private StreamWriter? _log;
    private DateTime _pendingSaved;

    /// <param name="Carry">Time already spent, for an interrupted analysis that is resumed; null = from the history.</param>
    /// <param name="Level">The resource level chosen for this project; null = the one in Config.</param>
    private sealed record QueueItem(string Path, string Name, string Output, bool Fresh, TimeSpan? Carry = null, ResourceLevel? Level = null);

    /// <summary>What was running or queued, saved so an analysis cut short by an install, a crash or sign-out resumes.</summary>
    internal sealed record PendingWork(PendingRun? Running, List<PendingRun> Queue);

    /// <param name="Spent">Processing time of the running analysis so far (null for queued projects).</param>
    /// <param name="Level">The resource level chosen for the project; null = the one in Config.</param>
    internal sealed record PendingRun(string Path, bool Fresh, TimeSpan? Spent = null, ResourceLevel? Level = null);

    /// <summary>Something changed: queue, progress or a result.</summary>
    public event Action? Changed;

    /// <summary>An analysis ended (not raised for queued projects that were removed before starting).</summary>
    public event Action<string, RunResult>? Finished;

    /// <param name="core">How to start the core; null when it isn't available.</param>
    /// <param name="options">Core options from the settings, read when each analysis starts.</param>
    /// <param name="displayName">The user's name for a project folder, recorded in the run statistics.</param>
    /// <param name="pendingPath">Where the running and queued projects are saved (see <see cref="ResumePending"/>); null = not saved.</param>
    /// <param name="defaultLevel">The resource level from Config, for projects without one of their own.</param>
    public AnalysisRunner(SynchronizationContext ui, Func<CoreConfig?> core, Func<IEnumerable<string>> options, RunHistory history,
        Func<string, string>? displayName = null, string? pendingPath = null, Func<ResourceLevel>? defaultLevel = null)
    {
        _defaultLevel = defaultLevel ?? (() => ResourceLevels.Default);
        _pendingPath = pendingPath;
        _ui = ui;
        _core = core;
        _options = options;
        _history = history;
        _displayName = displayName ?? Path.GetFileName;
    }

    public ActiveRun? Current { get; private set; }

    /// <summary>True while an analysis runs or is queued.</summary>
    public bool IsBusy => Current != null || _queue.Count > 0;

    public int QueuedCount => _queue.Count;

    public bool IsRunning(string projectPath) => Current != null && SamePath(Current.ProjectPath, projectPath);

    /// <summary>1-based position in the queue, or 0 when not queued.</summary>
    public int QueuePosition(string projectPath) => _queue.FindIndex(q => SamePath(q.Path, projectPath)) + 1;

    public bool IsQueued(string projectPath) => QueuePosition(projectPath) > 0;

    public RunResult? LastResult(string projectPath) => _history.Get(projectPath);

    /// <summary>The resource level chosen for a running or queued project; null = the one in Config (or not queued).</summary>
    public ResourceLevel? LevelOverride(string projectPath) =>
        IsRunning(projectPath) ? Current!.LevelOverride : _queue.Find(q => SamePath(q.Path, projectPath))?.Level;

    /// <summary>
    /// Chooses the resource level of a running or queued project (null = the one in Config). A running analysis
    /// changes at once; a queued project raised above the Config level moves to the front of the queue.
    /// </summary>
    public void SetLevel(string projectPath, ResourceLevel? level)
    {
        if (IsRunning(projectPath))
        {
            Current!.LevelOverride = level;
            ApplyLevel();
        }
        else if (_queue.FindIndex(q => SamePath(q.Path, projectPath)) is >= 0 and var i)
        {
            var item = _queue[i] with { Level = level };
            _queue.RemoveAt(i);
            _queue.Insert(level > _defaultLevel() ? 0 : i, item);
        }
        else
            return;
        SavePending();
        Changed?.Invoke();
    }

    /// <summary>Applies the Config level to a running analysis that has no level of its own (after Config is saved).</summary>
    public void ApplyDefaultLevel()
    {
        if (Current is { LevelOverride: null })
        {
            ApplyLevel();
            Changed?.Invoke();
        }
    }

    private void ApplyLevel()
    {
        if (Current is not { } run)
            return;
        ResourceLevel level = run.LevelOverride ?? _defaultLevel();
        if (level == run.Level)
            return;
        run.Level = level;
        string line;
        try
        {
            _job?.Apply(level);
            line = $"# Resources: changed to {level.Describe()}";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            line = $"# Resources: could not change to {level}: {ex.Message}";
        }
        if (_log is { } log)
            lock (log)
                log.WriteLine(line);
    }

    /// <summary>Queues a project; it starts right away when nothing else runs.</summary>
    /// <param name="fresh">Clear the project's cached work first, so every step runs again (the core's <c>--fresh</c>).</param>
    public void Enqueue(Project project, bool fresh = false)
    {
        if (IsRunning(project.Path) || IsQueued(project.Path) || project.OutputPath.Length == 0)
            return;
        _queue.Add(new QueueItem(project.Path, project.Name, project.OutputPath, fresh));
        StartNext();
        SavePending();
        Changed?.Invoke();
    }

    /// <summary>
    /// Queues again what was running or queued when the app last stopped without the user stopping it (an install,
    /// a crash, signing out). The interrupted analysis goes first and continues from the core's cache, keeping the time
    /// already spent. <paramref name="find"/> returns the project, or null when it can't be analysed any more.
    /// Returns the names of the projects queued again.
    /// </summary>
    public List<string> ResumePending(Func<string, Project?> find)
    {
        var resumed = new List<string>();
        if (LoadPending(_pendingPath) is not { } pending)
            return resumed;
        foreach (var item in ResumeOrder(pending))
        {
            if (find(item.Path) is not { } project || project.OutputPath.Length == 0 || IsRunning(project.Path) || IsQueued(project.Path))
                continue;
            _queue.Add(new QueueItem(project.Path, project.Name, project.OutputPath, item.Fresh, item.Spent, item.Level));
            resumed.Add(project.Path);
        }
        StartNext();
        SavePending();
        Changed?.Invoke();
        return resumed;
    }

    /// <summary>The interrupted analysis first, then the queue in its order.</summary>
    internal static List<PendingRun> ResumeOrder(PendingWork pending) =>
        // A run from scratch already cleared its cache, so continuing it isn't from scratch any more.
        [.. pending.Running is { } r ? [r with { Fresh = false }] : Array.Empty<PendingRun>(), .. pending.Queue ?? []];

    internal static PendingWork? LoadPending(string? path)
    {
        try
        {
            return path != null && File.Exists(path) ? JsonSerializer.Deserialize<PendingWork>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Saves the running and queued projects; a failed save only means nothing is resumed.</summary>
    private void SavePending()
    {
        if (_pendingPath == null)
            return;
        _pendingSaved = DateTime.Now;
        var pending = new PendingWork(
            Current is { } run ? new PendingRun(run.ProjectPath, run.Fresh, run.TotalElapsed, run.LevelOverride) : null,
            _queue.Select(q => new PendingRun(q.Path, q.Fresh, q.Carry, q.Level)).ToList());
        try
        {
            if (pending.Running == null && pending.Queue.Count == 0)
            {
                File.Delete(_pendingPath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath)!);
            File.WriteAllText(_pendingPath, JsonSerializer.Serialize(pending));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Stops a running analysis (the core resumes from its cache next time) or removes it from the queue.</summary>
    public void Cancel(string projectPath)
    {
        if (_queue.RemoveAll(q => SamePath(q.Path, projectPath)) > 0)
        {
            SavePending();
            Changed?.Invoke();
        }
        if (Current != null && IsRunning(projectPath))
        {
            Current.Cancelled = true;
            Kill();
        }
    }

    /// <summary>Empties the queue and stops the running analysis.</summary>
    public void CancelAll()
    {
        _queue.Clear();
        if (Current != null)
        {
            Current.Cancelled = true;
            Kill();
        }
        Changed?.Invoke();
    }

    private void StartNext()
    {
        if (Current != null || _queue.Count == 0)
            return;
        var (path, name, output, fresh, carry, levelOverride) = _queue[0];
        _queue.RemoveAt(0);

        string logPath = Path.Combine(AppPaths.Logs, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{Sanitize(name)}.log");
        var run = new ActiveRun(path, name, logPath, carry ?? CarriedTime(_history.Get(path), fresh))
        {
            Fresh = fresh, LevelOverride = levelOverride, Level = levelOverride ?? _defaultLevel(),
        };
        Current = run;
        SavePending();

        StreamWriter? log = null;
        try
        {
            Directory.CreateDirectory(AppPaths.Logs);
            log = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            List<string> options = [.. _options()];
            if (fresh)
                options.Add("--fresh");
            log.WriteLine($"# Project:  {path}");
            log.WriteLine($"# Output:   {output}");
            log.WriteLine($"# Started:  {run.StartedAt:yyyy-MM-dd HH:mm:ss}");
            if (run.Before > TimeSpan.Zero)
                log.WriteLine($"# Continues an unfinished analysis: {RunStatus.FormatElapsed(run.Before)} spent before"
                    + (carry != null ? " (resumed after the app was closed)" : ""));
            log.WriteLine($"# Build:    {BuildInfo.Built}");
            log.WriteLine($"# Options:  {(options.Count > 0 ? string.Join(' ', options) : "(defaults)")}");
            log.WriteLine($"# Claude:   {ClaudeProfile(options)}");
            log.WriteLine($"# Resources: {run.Level.Describe()}" + (levelOverride != null ? " (chosen for this project)" : ""));

            CoreConfig? core = _core();
            if (core == null)
            {
                log.WriteLine("# The analysis engine is not available. Run deploy.cmd to repair the install.");
                log.Dispose();
                Complete(run, RunOutcome.Failed, "The analysis engine is not available. Run deploy.cmd to repair the install.");
                return;
            }

            // Recorded in the run statistics, so a record leads back to this log and the name shown in the app.
            List<string> runOptions = [.. options, "--log-file", logPath, "--project-name", _displayName(path),
                "--resource-use", run.Level.Describe() + (levelOverride != null ? ", chosen for this project" : "")];
            var process = new Process { StartInfo = core.RunCommand(path, output, runOptions), EnableRaisingEvents = true };
            var stderr = new List<string>();
            process.OutputDataReceived += (_, e) => OnOutput(run, log, e.Data);
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                    return;
                lock (log)
                {
                    log.WriteLine(e.Data);
                    stderr.Add(e.Data);
                    if (stderr.Count > 20)
                        stderr.RemoveAt(0);
                }
            };
            process.Exited += (_, _) =>
            {
                process.WaitForExit();
                int code = process.ExitCode;
                string tail;
                lock (log)
                {
                    tail = string.Join("\n", stderr.TakeLast(5));
                    _ui.Post(_ => OnExited(run, log, code, tail), null);
                }
            };
            process.Start();
            _log = log;
            _job = LimitResources(process, run.Level, log);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
        }
        catch (Exception ex)
        {
            log?.Dispose();
            Complete(run, RunOutcome.Failed, $"Could not start the analysis: {ex.Message}");
        }
    }

    /// <summary>Puts the core in a job with the level's limits; on failure it runs unlimited and the log says why.</summary>
    private static ResourceJob? LimitResources(Process process, ResourceLevel level, StreamWriter log)
    {
        ResourceJob? job = null;
        try
        {
            job = new ResourceJob();
            job.Apply(level);
            job.Add(process);
            return job;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            job?.Dispose();
            lock (log)
                log.WriteLine($"# Resources: could not be limited, running without a limit: {ex.Message}");
            return null;
        }
    }

    private void OnOutput(ActiveRun run, StreamWriter log, string? line)
    {
        if (line == null)
            return;
        lock (log)
            log.WriteLine(line);
        var e = CoreEvent.Parse(line);
        if (e == null)
            return;
        switch (e.Event)
        {
            case "finished":
                run.GenericReport = e.Generic;
                run.Languages = e.Languages;
                return;
            case "error":
                run.FinalMessage = e.Message;
                run.FinalMessageTemporary = e.Temporary;
                return;
            case "stage_started" or "progress" or "activity":
                _ui.Post(_ =>
                {
                    if (e.Event == "stage_started")
                        (run.Stage, run.Percent, run.Activity) = (e.Stage, null, null);
                    else if (e.Event == "progress")
                        run.Percent = e.Percent ?? run.Percent;
                    else
                        (run.Percent, run.Activity) = (null, e.Message);
                    // Keeps the time spent fresh in case the app is killed (an install with -Force, sign-out).
                    if (DateTime.Now - _pendingSaved > TimeSpan.FromSeconds(15))
                        SavePending();
                    Changed?.Invoke();
                }, null);
                return;
        }
    }

    private void OnExited(ActiveRun run, StreamWriter log, int exitCode, string stderrTail)
    {
        _process?.Dispose();
        _process = null;
        _job?.Dispose();
        _job = null;
        _log = null;
        var (outcome, message) = run.Cancelled ? (RunOutcome.Cancelled, "Stopped by you. Analysing again continues where it stopped.")
            : exitCode == 0 ? (RunOutcome.Succeeded, run.GenericReport ? "No template fits; wrote a general report." : "")
            : (run.FinalMessageTemporary ? RunOutcome.Blocked : RunOutcome.Failed, run.FinalMessage is { Length: > 0 } m ? m
                : stderrTail.Length > 0 ? stderrTail : $"The analysis ended with exit code {exitCode}.");
        lock (log)
        {
            log.WriteLine($"# Finished: {DateTime.Now:yyyy-MM-dd HH:mm:ss}, {outcome.ToString().ToLowerInvariant()}, " +
                $"elapsed {RunStatus.FormatElapsed(run.Elapsed)}"
                + (run.Before > TimeSpan.Zero ? $", {RunStatus.FormatElapsed(run.TotalElapsed)} in total" : "")
                + $" (exit code {exitCode})");
            log.Dispose();
        }
        Complete(run, outcome, message);
    }

    private void Complete(ActiveRun run, RunOutcome outcome, string message)
    {
        var finished = DateTime.Now;
        // A failed or stopped run keeps showing the languages the last finished one found.
        var result = new RunResult(outcome, message, run.LogPath, run.StartedAt, finished, run.GenericReport,
            run.Before + (finished - run.StartedAt), run.Languages ?? _history.Get(run.ProjectPath)?.Languages);
        Current = null;
        _history.Set(run.ProjectPath, result);
        SavePending();
        Finished?.Invoke(run.ProjectPath, result);
        StartNext();
        Changed?.Invoke();
    }

    private void Kill()
    {
        try
        {
            // The core starts helper processes (ffmpeg, Claude Code); stop them too.
            _process?.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    /// <summary>Stops for good when the app exits; what was running or queued is saved first and resumes next time.</summary>
    public void Dispose()
    {
        SavePending();
        _queue.Clear();
        Kill();
        _process?.Dispose();
        _job?.Dispose();
    }

    /// <summary>The Claude Code profile the core signs in with (its <c>--claude-profile</c>).</summary>
    internal static string ClaudeProfile(IReadOnlyList<string> options)
    {
        int i = options.ToList().IndexOf("--claude-profile");
        return i >= 0 && i + 1 < options.Count ? options[i + 1] : "(not set)";
    }

    /// <summary>
    /// Time to carry into a new run: the previous total when that run was stopped or failed (this one continues it),
    /// nothing after a finished analysis or for a run from scratch (a new analysis).
    /// </summary>
    internal static TimeSpan CarriedTime(RunResult? previous, bool fresh) =>
        !fresh && previous is { Unfinished: true } ? previous.TotalElapsed : TimeSpan.Zero;

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string clean = new(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return clean.Length > 60 ? clean[..60] : clean;
    }
}
