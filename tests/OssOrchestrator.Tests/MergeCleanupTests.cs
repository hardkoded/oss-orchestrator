using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class MergeCleanupTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_merged_pr_asks_the_live_worker_once() =>
        Assert.Equal(CleanupStep.Send, MergeCleanup.Next(merged: true, live: true, idle: true, sentAt: null, Now));

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Without_a_merge_or_a_live_worker_the_session_ends_at_once(bool merged, bool live) =>
        Assert.Equal(CleanupStep.End, MergeCleanup.Next(merged, live, idle: false, sentAt: null, Now));

    [Fact]
    public void A_busy_worker_is_waited_for() =>
        Assert.Equal(CleanupStep.Wait, MergeCleanup.Next(true, true, idle: false, Now.AddMinutes(-14), Now));

    [Theory]
    [InlineData(true, -1)]
    [InlineData(false, -15)]
    public void The_session_ends_when_the_worker_is_idle_or_too_slow(bool idle, int sentMinutesAgo) =>
        Assert.Equal(CleanupStep.End, MergeCleanup.Next(true, true, idle, Now.AddMinutes(sentMinutesAgo), Now));
}
