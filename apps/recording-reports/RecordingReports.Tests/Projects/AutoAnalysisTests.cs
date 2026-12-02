namespace RecordingReports.Tests.Projects;

public sealed class AutoAnalysisTests
{
    private static readonly DateTime Since = new(2026, 10, 23, 9, 0, 0, DateTimeKind.Utc);
    private static readonly AppSettings On = new() { AutoAnalyse = true, AutoAnalyseSinceUtc = Since };

    private static Project NewProject(DateTime created, DateTime newestMedia, ProjectState state = ProjectState.NotAnalysed) =>
        new("p", @"C:\p", newestMedia, 3, @"C:\out\p", null, state, created, newestMedia);

    [Fact]
    public void New_project_starts_once_its_files_have_settled()
    {
        var project = NewProject(Since.AddMinutes(10), Since.AddMinutes(11));

        Assert.True(AutoAnalysis.IsSettling(project, On, null, Since.AddMinutes(12)));
        Assert.False(AutoAnalysis.ShouldStart(project, On, null, Since.AddMinutes(12)));
        Assert.True(AutoAnalysis.ShouldStart(project, On, null, Since.AddMinutes(13)));
    }

    [Fact]
    public void A_project_still_being_recorded_does_not_start_however_long_its_media_files_are_unchanged()
    {
        var project = NewProject(Since.AddMinutes(10), Since.AddMinutes(11)) with { Recording = true };

        Assert.True(AutoAnalysis.IsSettling(project, On, null, Since.AddHours(1)));
        Assert.False(AutoAnalysis.ShouldStart(project, On, null, Since.AddHours(1)));
        Assert.True(AutoAnalysis.ShouldStart(project with { Recording = false }, On, null, Since.AddHours(1)));
    }

    [Fact]
    public void A_settling_new_project_is_not_waiting_for_the_user()
    {
        var project = NewProject(Since.AddMinutes(10), Since.AddMinutes(11));
        Assert.False(AutoAnalysis.IsWaiting(project, On, null, Since.AddMinutes(12)));
        Assert.True(AutoAnalysis.IsWaiting(project, On, null, Since.AddMinutes(13)));
        // Without automatic analysis nothing starts by itself, so a new project is waiting at once.
        Assert.True(AutoAnalysis.IsWaiting(project, new AppSettings(), null, Since.AddMinutes(12)));
    }

    [Fact]
    public void Projects_from_before_the_option_was_turned_on_are_left_alone()
    {
        var old = NewProject(Since.AddMinutes(-1), Since.AddMinutes(-1));
        Assert.False(AutoAnalysis.ShouldStart(old, On, null, Since.AddHours(1)));
    }

    [Fact]
    public void Off_analysed_empty_or_already_attempted_projects_are_not_started()
    {
        var later = Since.AddHours(1);
        var project = NewProject(Since.AddMinutes(1), Since.AddMinutes(1));
        var failed = new RunResult(RunOutcome.Failed, "x", "", Since, Since);

        Assert.False(AutoAnalysis.ShouldStart(project, new AppSettings(), null, later));
        Assert.False(AutoAnalysis.ShouldStart(project, On, failed, later));
        Assert.False(AutoAnalysis.ShouldStart(project with { State = ProjectState.Analysed }, On, null, later));
        Assert.False(AutoAnalysis.ShouldStart(project with { State = ProjectState.Empty }, On, null, later));
    }

    [Fact]
    public void A_run_blocked_by_an_unavailable_service_is_started_again_by_itself()
    {
        var project = NewProject(Since.AddMinutes(1), Since.AddMinutes(1));
        var blocked = new RunResult(RunOutcome.Blocked, "Azure's firewall refused this computer.", "", Since, Since.AddMinutes(5));
        var due = Since.AddMinutes(5) + AutoAnalysis.RetryTime;

        Assert.False(AutoAnalysis.ShouldStart(project, On, blocked, due.AddSeconds(-1)));
        Assert.True(AutoAnalysis.ShouldStart(project, On, blocked, due));
        Assert.Equal(due, AutoAnalysis.NextTryUtc(project, On, blocked));
        // It keeps trying whether or not automatic analysis is on: the analysis was already under way.
        Assert.True(AutoAnalysis.ShouldStart(project, new AppSettings(), blocked, due));
        // ... but not while Meeting Recorder is still recording, and not for a project that has a report now.
        Assert.False(AutoAnalysis.ShouldStart(project with { Recording = true }, On, blocked, due));
        Assert.False(AutoAnalysis.ShouldStart(project with { State = ProjectState.Analysed }, On, blocked, due));
    }

    [Fact]
    public void A_blocked_project_is_not_retried_when_it_is_ignored_and_a_failure_is_never_retried()
    {
        var project = NewProject(Since.AddMinutes(1), Since.AddMinutes(1));
        var blocked = new RunResult(RunOutcome.Blocked, "x", "", Since, Since);
        var failed = new RunResult(RunOutcome.Failed, "x", "", Since, Since);
        var settings = new AppSettings { AutoAnalyse = true, AutoAnalyseSinceUtc = Since };
        settings.SetIgnored(project.Path, true);

        Assert.False(AutoAnalysis.IsRetrying(project, settings, blocked));
        Assert.Null(AutoAnalysis.NextTryUtc(project, settings, blocked));
        Assert.Null(AutoAnalysis.NextTryUtc(project, On, failed));
        Assert.False(AutoAnalysis.ShouldStart(project, On, failed, Since.AddDays(1)));
    }

    [Fact]
    public void Ignored_projects_are_not_started()
    {
        var settings = new AppSettings { AutoAnalyse = true, AutoAnalyseSinceUtc = Since };
        var project = NewProject(Since.AddMinutes(1), Since.AddMinutes(1));
        settings.SetIgnored(project.Path + "\\", true);

        Assert.True(settings.IsIgnored(project.Path));
        Assert.False(AutoAnalysis.ShouldStart(project, settings, null, Since.AddHours(1)));

        settings.SetIgnored(project.Path, false);
        Assert.Empty(settings.IgnoredProjects);
        Assert.True(AutoAnalysis.ShouldStart(project, settings, null, Since.AddHours(1)));
    }
}
