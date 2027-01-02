using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class PlannerTests
{
    private static readonly RepoSettings Auto = new("o/r", @"C:\r", Paused: false, Auto: true);

    private static PlanInput Input(int running = 0, RepoSettings[]? repos = null, IssueInfo[]? issues = null,
        string[]? ignored = null, Dictionary<string, long>? launched = null) => new(
            MaxTotal: 6, Running: running, Total: running, MaxSessions: 20,
            Repos: repos ?? [Auto],
            IssuesByRepo: new Dictionary<string, IReadOnlyList<IssueInfo>> { ["o/r"] = issues ?? [new(1, "a", false), new(2, "b", false)] },
            Ignored: new HashSet<string>(ignored ?? []),
            LaunchedAt: launched ?? new Dictionary<string, long>(),
            NowMs: 1_000_000_000);

    [Fact]
    public void Launches_lowest_numbers_up_to_the_free_slots()
    {
        var result = Planner.Plan(Input(running: 5));
        Assert.Equal([1], result.Select(r => r.Issue));
    }

    [Theory]
    [InlineData("ready", false, true)]
    [InlineData("ready", true, false)]
    [InlineData("building", false, true)]
    [InlineData("building", true, false)]
    [InlineData("failed", false, false)]
    [InlineData("conflicted", false, false)]
    public void Only_a_ready_or_building_PR_that_is_not_a_draft_frees_its_slot(string status, bool draft, bool expected)
    {
        Assert.Equal(expected, Planner.FreesSlot("cloud", new PrInfo(1, "u", 1, draft, "MERGEABLE", status)));
    }

    [Fact]
    public void A_PR_whose_mergeability_is_still_unknown_keeps_its_slot()
    {
        Assert.False(Planner.FreesSlot("cloud", new PrInfo(1, "u", 1, false, "UNKNOWN", "ready")));
    }

    [Fact]
    public void A_session_that_asked_a_question_frees_its_slot_even_without_a_PR()
    {
        Assert.True(Planner.FreesSlot("blocked", null));
        Assert.True(Planner.FreesSlot("waiting", null));
    }

    [Theory]
    [InlineData("waiting", false)]
    [InlineData("blocked", true)]
    [InlineData("cloud", true)]
    public void Only_a_session_waiting_on_an_issue_or_PR_is_left_out_of_max_sessions(string status, bool counts)
    {
        Assert.Equal(counts, Planner.CountsTowardMax(status));
    }

    [Fact]
    public void Only_a_cloud_session_holds_a_work_slot()
    {
        Assert.True(Planner.HoldsSlot(local: false));
        Assert.False(Planner.HoldsSlot(local: true));
    }

    [Fact]
    public void Local_sessions_leave_the_work_slots_free_and_still_count_toward_max_sessions()
    {
        // Six local sessions: no work slot is used, so the cloud can still take issues, up to max sessions.
        var input = MultiRepo(slots: 2) with { Running = 0, Total = 6, MaxSessions = 7 };
        Assert.Single(Planner.Plan(input));
        Assert.Empty(Planner.Plan(input with { Total = 7 }));
    }

    [Fact]
    public void Freed_sessions_in_the_total_still_count_toward_max_sessions()
    {
        var input = MultiRepo(slots: 10) with { Running = 5, Total = 11, MaxSessions = 12 };
        Assert.Single(Planner.Plan(input));
        Assert.Empty(Planner.Plan(input with { Total = 12 }));
    }

    [Fact]
    public void A_session_without_a_PR_keeps_its_slot()
    {
        Assert.False(Planner.FreesSlot("cloud", null));
    }

    [Fact]
    public void Global_limit_is_respected_when_full()
    {
        Assert.Empty(Planner.Plan(Input(running: 6)));
    }

    [Fact]
    public void Paused_or_non_auto_repos_are_skipped()
    {
        Assert.Empty(Planner.Plan(Input(repos: [Auto with { Paused = true }])));
        Assert.Empty(Planner.Plan(Input(repos: [Auto with { Auto = false }])));
    }

    [Fact]
    public void Assigned_ignored_and_recently_launched_issues_are_skipped()
    {
        var issues = new[] { new IssueInfo(1, "a", true), new IssueInfo(2, "b", false), new IssueInfo(3, "c", false) };
        var result = Planner.Plan(Input(issues: issues, ignored: ["o/r#2"], launched: new() { ["o/r#3"] = 1_000_000_000 - 60_000 }));
        Assert.Empty(result);
    }

    [Fact]
    public void Issues_labelled_in_progress_or_blocked_are_skipped()
    {
        var issues = new[]
        {
            new IssueInfo(1, "a", false, InProgress: true),
            new IssueInfo(2, "b", false, Blocked: true),
            new IssueInfo(3, "c", false),
        };
        var result = Planner.Plan(Input(issues: issues));
        Assert.Equal([3], result.Select(l => l.Issue));
    }

    private static PlanInput MultiRepo(int slots, Dictionary<string, long>? launched = null)
    {
        var names = new[] { "o/a", "o/b", "o/c", "o/d" };
        return new PlanInput(
            MaxTotal: slots, Running: 0, Total: 0, MaxSessions: 20,
            Repos: names.Select(n => new RepoSettings(n, @"C:\" + n[2..], Paused: false, Auto: true)).ToList(),
            IssuesByRepo: names.ToDictionary(n => n, n => (IReadOnlyList<IssueInfo>)[new IssueInfo(1, "x", false), new IssueInfo(2, "y", false)]),
            Ignored: new HashSet<string>(),
            LaunchedAt: launched ?? new Dictionary<string, long>(),
            NowMs: 1_000_000_000);
    }

    [Fact]
    public void Four_free_slots_take_one_issue_from_each_of_four_repos()
    {
        var result = Planner.Plan(MultiRepo(slots: 4));
        Assert.Equal(["o/a", "o/b", "o/c", "o/d"], result.Select(r => r.Repo));
        Assert.All(result, r => Assert.Equal(1, r.Issue));
    }

    [Fact]
    public void With_one_free_slot_the_repo_that_launched_longest_ago_goes_first()
    {
        var launched = new Dictionary<string, long>
        {
            ["o/a#1"] = 1_000_000_000 - 60_000,
            ["o/b#1"] = 1_000_000_000 - 120_000,
            ["o/c#1"] = 1_000_000_000 - 30_000,
        };
        var result = Planner.Plan(MultiRepo(slots: 1, launched));
        Assert.Equal("o/d", result.Single().Repo);
    }

    [Fact]
    public void A_launch_older_than_15_minutes_is_eligible_again()
    {
        var result = Planner.Plan(Input(issues: [new(3, "c", false)], launched: new() { ["o/r#3"] = 1_000_000_000 - 16 * 60_000 }));
        Assert.Equal([3], result.Select(r => r.Issue));
    }

    private static IssueInfo Top(int number, int? hour = null, bool assigned = false, bool inProgress = false, bool blocked = false) =>
        new(number, "t", assigned, inProgress, blocked, TopPriority: true,
            PrioritySince: hour is int h ? new DateTimeOffset(2026, 1, 1, h, 0, 0, TimeSpan.Zero) : null);

    private static PlanInput TwoRepos(int slots, IssueInfo[] a, IssueInfo[] b) => Input(running: 6 - slots,
        repos: [Auto, Auto with { Repo = "o/s" }]) with
    {
        IssuesByRepo = new Dictionary<string, IReadOnlyList<IssueInfo>> { ["o/r"] = a, ["o/s"] = b },
    };

    [Fact]
    public void Top_priority_goes_before_lower_numbers_and_other_repos()
    {
        var result = Planner.Plan(TwoRepos(1, [new(1, "a", false)], [new(2, "b", false), Top(9, hour: 1)]));
        Assert.Equal([new Launch("o/s", 9)], result);
    }

    [Fact]
    public void Top_priority_issues_start_in_the_order_they_were_marked_and_an_unknown_time_goes_last()
    {
        var result = Planner.Plan(TwoRepos(3, [Top(1), Top(2, hour: 5)], [Top(3, hour: 2)]));
        Assert.Equal([3, 2, 1], result.Select(r => r.Issue));
    }

    [Fact]
    public void Slots_left_after_top_priority_are_shared_in_turns()
    {
        var result = Planner.Plan(TwoRepos(3, [new(1, "a", false), new(2, "a", false), Top(8, hour: 1)], [new(3, "b", false)]));
        Assert.Equal([8, 1, 3], result.Select(r => r.Issue));
    }

    [Fact]
    public void Top_priority_waits_for_a_free_slot()
    {
        Assert.Empty(Planner.Plan(Input(running: 6, issues: [Top(1, hour: 1)])));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Top_priority_does_not_start_in_a_paused_or_non_auto_repo(bool paused, bool auto)
    {
        Assert.Empty(Planner.Plan(Input(repos: [Auto with { Paused = paused, Auto = auto }], issues: [Top(1, hour: 1)])));
    }

    [Fact]
    public void Top_priority_does_not_start_an_issue_that_is_not_free()
    {
        var result = Planner.Plan(Input(
            issues: [Top(1, assigned: true), Top(2, inProgress: true), Top(3, blocked: true), Top(4), Top(5)],
            ignored: ["o/r#4"], launched: new() { ["o/r#5"] = 1_000_000_000 }));
        Assert.Empty(result);
    }
}
