using OssOrchestrator.Web;
using OssOrchestrator.Web.Data;

namespace OssOrchestrator.Tests;

public class AgentProfileTests
{
    private static AgentProfileDoc Profile() => new()
    {
        Id = "agent-1",
        Name = " fx worker ",
        Pwd = "/Users/me/worktrees",
        Repo = "o/a",
        Model = " ",
        PermissionMode = "",
    };

    [Fact]
    public void A_profile_is_trimmed_and_blank_choices_become_defaults()
    {
        var profile = Profile();

        Assert.Null(AgentProfileDoc.Validate(profile));
        Assert.Equal(("fx worker", null, "full-access"), (profile.Name, profile.Model, profile.PermissionMode));
    }

    [Theory]
    [InlineData("", "/Users/me/worktrees", "o/a", "full-access")]
    [InlineData("w", "relative/path", "o/a", "full-access")]
    [InlineData("w", "/tmp/x", "no-slash", "full-access")]
    [InlineData("w", "/tmp/x", "o/a", "yolo")]
    public void An_unusable_profile_is_rejected(string name, string pwd, string repo, string mode)
    {
        var profile = Profile();
        (profile.Name, profile.Pwd, profile.Repo, profile.PermissionMode) = (name, pwd, repo, mode);

        Assert.NotNull(AgentProfileDoc.Validate(profile));
    }

    [Fact]
    public void A_dashboard_message_is_trimmed_and_checked()
    {
        var (command, error) = CommandFactory.Build("message", "o/a", 7, "  stop when green  ", "me");
        Assert.Null(error);
        Assert.Equal("stop when green", command!.Value);

        Assert.NotNull(CommandFactory.Build("message", "o/a", 7, "  ", "me").Error);
        Assert.NotNull(CommandFactory.Build("message", "o/a", 7, new string('x', 4001), "me").Error);
        Assert.Equal("Message a #7", Activity.Describe(new CommandDoc { Type = "message", Repo = "o/a", Issue = 7 }));
    }
}
