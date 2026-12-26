using System.Text.Json;
using System.Text.Json.Nodes;
using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class SleepScheduleTests
{
    private static SleepDoc On() => new() { Enabled = true };

    // 2026-12-28 is a Monday.
    [Theory]
    [InlineData("2026-12-28T05:59:00", true)]    // Monday before 6
    [InlineData("2026-12-28T06:00:00", false)]
    [InlineData("2026-12-28T12:00:00", false)]
    [InlineData("2026-12-28T17:59:00", false)]
    [InlineData("2026-12-28T18:00:00", true)]    // Monday evening
    [InlineData("2026-12-31T23:30:00", true)]    // Thursday night
    [InlineData("2027-01-01T03:00:00", true)]    // Friday early morning
    [InlineData("2027-01-02T12:00:00", true)]    // Saturday, all day
    [InlineData("2027-01-03T12:00:00", true)]    // Sunday, all day
    public void The_default_schedule_sleeps_at_night_and_all_weekend(string local, bool asleep) =>
        Assert.Equal(asleep, SleepSchedule.IsSleeping(On(), DateTime.Parse(local)));

    [Fact]
    public void A_schedule_that_is_off_never_sleeps() =>
        Assert.False(SleepSchedule.IsSleeping(new SleepDoc(), DateTime.Parse("2027-01-02T12:00:00")));

    [Fact]
    public void A_daytime_window_and_equal_hours_are_read_as_written()
    {
        var day = new SleepDoc { Enabled = true, AllDayDays = [], NightStart = 13, NightEnd = 15 };
        Assert.True(SleepSchedule.IsSleeping(day, DateTime.Parse("2026-12-28T14:00:00")));
        Assert.False(SleepSchedule.IsSleeping(day, DateTime.Parse("2026-12-28T15:00:00")));
        var none = new SleepDoc { Enabled = true, AllDayDays = [], NightStart = 6, NightEnd = 6 };
        Assert.False(SleepSchedule.IsSleeping(none, DateTime.Parse("2026-12-28T06:00:00")));
    }

    [Fact]
    public void A_schedule_is_parsed_from_the_dashboard_form()
    {
        var (sleep, error) = SleepSchedule.Parse("true|0,6,6|20|7");
        Assert.Null(error);
        Assert.Equal((true, 20, 7), (sleep!.Enabled, sleep.NightStart, sleep.NightEnd));
        Assert.Equal([0, 6], sleep.AllDayDays);
        Assert.Empty(SleepSchedule.Parse("false||18|6").Sleep!.AllDayDays);
    }

    [Theory]
    [InlineData("")]
    [InlineData("true|0|18")]
    [InlineData("yes|0|18|6")]
    [InlineData("true|7|18|6")]
    [InlineData("true|0|24|6")]
    [InlineData("true|0|18|x")]
    public void A_bad_schedule_is_refused(string value) => Assert.NotNull(SleepSchedule.Parse(value).Error);

    [Fact]
    public void The_schedule_command_replaces_the_config_schedule()
    {
        var config = new ConfigDoc();
        var cmd = new CommandDoc { Type = "sleep_schedule", Value = JsonSerializer.SerializeToElement("true|6|22|5") };
        Assert.Equal("sleeping schedule on", Applier.Apply(config, cmd));
        Assert.Equal((true, 22, 5), (config.Sleep.Enabled, config.Sleep.NightStart, config.Sleep.NightEnd));
        cmd.Value = JsonSerializer.SerializeToElement("true|9|22|5");
        Assert.StartsWith("unknown schedule", Applier.Apply(config, cmd));
        Assert.Equal(22, config.Sleep.NightStart);
    }

    private const string Head = "0123456789012345678901234567890123456789";

    // An unmarked PR of mine with green checks: nothing in it says a worker judged it ready.
    private static JsonElement Unmarked() => JsonSerializer.SerializeToElement(JsonNode.Parse("""
        {"data":{"viewer":{"login":"me"},"repository":{"defaultBranchRef":{"name":"main"},"pullRequest":{
          "isDraft":false,"isCrossRepository":false,"mergeable":"MERGEABLE","reviewDecision":null,"baseRefName":"main",
          "headRefOid":"HEAD","author":{"login":"me"},"labels":{"nodes":[]},
          "comments":{"nodes":[{"body":"looks fine","createdAt":"2026-01-02T00:00:00Z","author":{"login":"me","__typename":"User"}}]},
          "reviews":{"nodes":[]},
          "reviewThreads":{"totalCount":0,"nodes":[]},
          "commits":{"nodes":[{"commit":{"oid":"HEAD","committedDate":"2026-01-01T00:00:00Z","statusCheckRollup":{"contexts":{"totalCount":1,
            "nodes":[{"status":"COMPLETED","conclusion":"SUCCESS"}]}}}}]}
        }}}}
        """.Replace("HEAD", Head)));

    [Fact]
    public void While_sleeping_an_unmarked_green_pr_is_merged_but_awake_it_is_not()
    {
        Assert.Equal("it has no ready-to-merge label", AutoMerge.Refusal(Unmarked()).Reason);
        Assert.Equal((null, Head), AutoMerge.Refusal(Unmarked(), sleeping: true));
    }

    [Fact]
    public void While_sleeping_a_person_writing_after_the_last_commit_holds_the_pr()
    {
        var pr = JsonNode.Parse(Unmarked().GetRawText())!;
        pr["data"]!["repository"]!["pullRequest"]!["comments"]!["nodes"]!.AsArray().Add(JsonNode.Parse(
            """{"body":"wait","createdAt":"2026-01-02T00:00:00Z","author":{"login":"someone","__typename":"User"}}"""));
        Assert.Equal("a person wrote on it after its last commit", AutoMerge.Refusal(JsonSerializer.SerializeToElement(pr), sleeping: true).Reason);
    }

    [Fact]
    public void While_sleeping_a_pr_that_is_not_green_or_not_mine_is_still_kept_open()
    {
        var red = JsonNode.Parse(Unmarked().GetRawText())!;
        red["data"]!["repository"]!["pullRequest"]!["commits"]!["nodes"]![0]!["commit"]!["statusCheckRollup"]!["contexts"]!["nodes"]![0] =
            JsonNode.Parse("""{"status":"COMPLETED","conclusion":"FAILURE"}""");
        Assert.Equal("its checks are not all green", AutoMerge.Refusal(JsonSerializer.SerializeToElement(red), sleeping: true).Reason);
        var other = JsonNode.Parse(Unmarked().GetRawText())!;
        other["data"]!["repository"]!["pullRequest"]!["author"] = JsonNode.Parse("""{"login":"stranger"}""");
        Assert.Equal("someone else opened it", AutoMerge.Refusal(JsonSerializer.SerializeToElement(other), sleeping: true).Reason);
    }
}
