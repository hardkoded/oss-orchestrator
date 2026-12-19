using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class StaleSessionsTests
{
    private static SessionStatus Last(string status = "cloud") => new()
    {
        Issue = 2,
        Status = status,
        PrNumber = 9,
        PrUrl = "https://example.test/pr/9",
        PrStatus = "ready",
        PrMergeable = "MERGEABLE",
    };

    [Theory]
    [InlineData("blocked")]
    [InlineData("waiting")]
    [InlineData("cloud")]
    public void Keeps_the_last_status_when_the_labels_were_not_read(string status) =>
        Assert.Equal(status, StaleSessions.Status(2, null, null, Last(status)));

    [Fact]
    public void Labels_that_were_read_win_over_the_last_status() =>
        Assert.Equal("cloud", StaleSessions.Status(2, new HashSet<int>(), new HashSet<int>(), Last("blocked")));

    [Fact]
    public void A_session_never_published_is_a_cloud_one() => Assert.Equal("cloud", StaleSessions.Status(2, null, null, null));

    [Fact]
    public void The_last_PR_still_frees_its_slot()
    {
        var pr = StaleSessions.LastPr(Last());
        Assert.Equal(9, pr?.Number);
        Assert.True(Planner.FreesSlot("cloud", pr));
    }

    [Fact]
    public void A_PR_GitHub_had_not_judged_keeps_its_slot()
    {
        var last = Last();
        last.PrMergeable = "UNKNOWN";
        Assert.False(Planner.FreesSlot("cloud", StaleSessions.LastPr(last)));
    }

    [Fact]
    public void There_is_no_last_PR_without_one() => Assert.Null(StaleSessions.LastPr(new SessionStatus()));
}
