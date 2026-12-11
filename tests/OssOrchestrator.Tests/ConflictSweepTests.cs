using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public sealed class ConflictSweepTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(30);

    private static PrInfo Pr(string status, string mergeable = "MERGEABLE", int number = 12, bool checksRunning = false) =>
        new(number, $"https://github.com/o/a/pull/{number}", 7, false, mergeable, status, ChecksRunning: checksRunning);

    private static NudgeEntry Last(int pr = 12, string status = "conflicted", double minutesAgo = 5) =>
        new() { Pr = pr, Status = status, At = Now.AddMinutes(-minutesAgo) };

    [Theory]
    [InlineData("UNKNOWN", true)]
    [InlineData("MERGEABLE", false)]
    [InlineData("CONFLICTING", false)]
    public void Unknown_mergeable_means_github_has_not_recomputed_yet(string mergeable, bool expected) =>
        Assert.Equal(expected, ConflictSweep.AwaitingMergeable(Pr("pending", mergeable)));

    [Fact]
    public void A_conflicted_pr_found_by_the_sweep_is_reported()
    {
        Assert.True(ConflictSweep.ShouldNotify(Pr("conflicted", "CONFLICTING"), null, Now, Every));
        Assert.True(ConflictSweep.ShouldNotify(Pr("failed"), Last(status: "failed", minutesAgo: 31), Now, Every));
    }

    [Fact]
    public void The_same_conflict_is_not_repeated_within_the_nudge_interval()
    {
        Assert.False(ConflictSweep.ShouldNotify(Pr("conflicted", "CONFLICTING"), Last(), Now, Every));
        // A new PR, or a new status on the same PR, is news again.
        Assert.True(ConflictSweep.ShouldNotify(Pr("conflicted", "CONFLICTING", number: 13), Last(), Now, Every));
        Assert.True(ConflictSweep.ShouldNotify(Pr("failed"), Last(), Now, Every));
    }

    [Fact]
    public void Nothing_is_reported_for_a_healthy_running_or_missing_pr()
    {
        Assert.False(ConflictSweep.ShouldNotify(Pr("ready"), null, Now, Every));
        Assert.False(ConflictSweep.ShouldNotify(Pr("pending", "UNKNOWN"), null, Now, Every));
        Assert.False(ConflictSweep.ShouldNotify(Pr("failed", checksRunning: true), null, Now, Every));
        Assert.False(ConflictSweep.ShouldNotify(null, null, Now, Every));
    }

    [Fact]
    public void Only_a_known_healthy_pr_forgets_the_last_report()
    {
        Assert.True(ConflictSweep.ShouldForget(Pr("ready")));
        // Right after a merge GitHub says UNKNOWN: the old report must survive until the PR settles.
        Assert.False(ConflictSweep.ShouldForget(Pr("ready", "UNKNOWN")));
        Assert.False(ConflictSweep.ShouldForget(Pr("pending", "UNKNOWN")));
        Assert.False(ConflictSweep.ShouldForget(Pr("failed", checksRunning: true)));
        Assert.False(ConflictSweep.ShouldForget(Pr("conflicted", "CONFLICTING")));
    }
}
