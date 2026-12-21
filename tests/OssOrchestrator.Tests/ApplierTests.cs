using System.Text.Json;
using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class ApplierTests
{
    private static CommandDoc Command(string type, int value) => new() { Type = type, Value = JsonSerializer.SerializeToElement(value) };

    [Fact]
    public void Lowering_max_sessions_lowers_the_work_slots_too()
    {
        var config = new ConfigDoc { MaxTotal = 6, MaxSessions = 20 };

        Applier.Apply(config, Command("sessions", 4));

        Assert.Equal((4, 4), (config.MaxSessions, config.MaxTotal));
    }

    [Theory]
    [InlineData("sessions", 0)]
    [InlineData("sessions", 21)]
    [InlineData("limit", 11)]
    public void A_value_out_of_range_changes_nothing(string type, int value)
    {
        var config = new ConfigDoc { MaxTotal = 6, MaxSessions = 10 };

        var result = Applier.Apply(config, Command(type, value));

        Assert.Equal((10, 6), (config.MaxSessions, config.MaxTotal));
        Assert.NotNull(OssOrchestrator.Web.Activity.Problem(new OssOrchestrator.Web.Data.CommandDoc { Result = result }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Conflict_messages_follow_the_command_value(bool on)
    {
        var config = new ConfigDoc { ConflictMessages = !on };

        Applier.Apply(config, new CommandDoc { Type = "conflict_messages", Value = JsonSerializer.SerializeToElement(on) });

        Assert.Equal(on, config.ConflictMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Copilot_review_follows_the_command_value(bool on)
    {
        var config = new ConfigDoc { CopilotReview = !on };

        Applier.Apply(config, new CommandDoc { Type = "copilot_review", Value = JsonSerializer.SerializeToElement(on) });

        Assert.Equal(on, config.CopilotReview);
    }
}
