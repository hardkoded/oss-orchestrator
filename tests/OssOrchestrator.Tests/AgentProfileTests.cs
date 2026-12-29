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
        Assert.Equal(("fx worker", null, "full-access", "fx"), (profile.Name, profile.Model, profile.PermissionMode, profile.Agent));
    }

    [Fact]
    public void An_opencode_profile_needs_a_provider_model_id_and_is_not_for_herdr()
    {
        var profile = Profile();
        profile.Agent = " opencode ";
        profile.Model = " opencode/deepseek-v4.1-flash-free ";
        Assert.Null(AgentProfileDoc.Validate(profile));
        Assert.Equal(("opencode", "opencode/deepseek-v4.1-flash-free"), (profile.Agent, profile.Model));

        profile.Model = "deepseek-v4.1-flash-free";
        Assert.NotNull(AgentProfileDoc.Validate(profile));

        profile.Model = AgentProfileDoc.OpenCodeDefaultModel;
        profile.HerdrSpace = "OSS";
        Assert.NotNull(AgentProfileDoc.Validate(profile));

        profile.HerdrSpace = null;
        profile.Agent = "claude";
        Assert.NotNull(AgentProfileDoc.Validate(profile));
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

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    public void A_live_session_count_between_1_and_10_is_accepted(int live)
    {
        var profile = Profile();
        profile.MaxLiveSessions = live;

        Assert.Null(AgentProfileDoc.Validate(profile));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(11)]
    public void A_live_session_count_outside_1_to_10_is_rejected(int live)
    {
        var profile = Profile();
        profile.MaxLiveSessions = live;

        Assert.NotNull(AgentProfileDoc.Validate(profile));
    }

    [Fact]
    public void A_remote_profile_needs_an_ssh_host_and_posix_folders_on_it()
    {
        var profile = Profile();
        (profile.Host, profile.RepoFolder, profile.Pwd) = (" winbox-wsl ", "/home/dario/Code/o/a", "/home/dario/worktrees");
        Assert.Null(AgentProfileDoc.Validate(profile));
        Assert.Equal(("winbox-wsl", "/home/dario/Code/o/a"), (profile.Host, profile.RepoFolder));

        (profile.Host, profile.RepoFolder, profile.Pwd) = ("winbox-wsl", "", "/home/dario/worktrees");
        Assert.NotNull(AgentProfileDoc.Validate(profile));

        (profile.Host, profile.RepoFolder, profile.Pwd) = ("winbox-wsl", "/home/dario/Code/o/a", @"C:\worktrees");
        Assert.NotNull(AgentProfileDoc.Validate(profile));

        (profile.Host, profile.RepoFolder, profile.Pwd) = ("user@winbox-wsl", "/home/dario/Code/o/a", "/home/dario/worktrees");
        Assert.Null(AgentProfileDoc.Validate(profile));

        (profile.Host, profile.RepoFolder, profile.Pwd) = ("win box; rm -rf /", "/home/dario/Code/o/a", "/home/dario/worktrees");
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
