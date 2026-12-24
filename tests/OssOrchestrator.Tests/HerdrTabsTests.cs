using OssOrchestrator.Agent;
using OssOrchestrator.Web;
using OssOrchestrator.Web.Data;

namespace OssOrchestrator.Tests;

public class HerdrTabsTests
{
    private static OssOrchestrator.Agent.AgentProfileDoc Profile(string? mode = "full-access", string? model = null, string? effort = null) =>
        new() { Id = "a", Name = "w", Pwd = "/w", Repo = "o/a", PermissionMode = mode, Model = model, Effort = effort, HerdrSpace = "OSS" };

    [Fact]
    public void Full_access_skips_the_permission_prompts_nobody_answers()
    {
        Assert.Equal(["claude", "--dangerously-skip-permissions"], HerdrTabs.ClaudeArgv(Profile()));
        Assert.Equal(["claude", "--dangerously-skip-permissions"], HerdrTabs.ClaudeArgv(Profile(mode: null)));
    }

    [Fact]
    public void Ask_keeps_the_prompts_and_auto_uses_the_auto_mode()
    {
        Assert.Equal(["claude"], HerdrTabs.ClaudeArgv(Profile("ask")));
        Assert.Equal(["claude", "--permission-mode", "auto"], HerdrTabs.ClaudeArgv(Profile("auto")));
        Assert.Equal(["claude"], HerdrTabs.ClaudeArgv(Profile("plan")));
    }

    [Fact]
    public void The_model_and_effort_are_passed_when_set()
    {
        Assert.Equal(["claude", "--model", "opus", "--effort", "high", "--permission-mode", "auto"],
            HerdrTabs.ClaudeArgv(Profile("auto", " opus ", "high")));
    }

    [Fact]
    public void The_tab_opens_unfocused_in_the_space_with_the_worker_prompt()
    {
        var args = HerdrTabs.TabNewArgs("sp1", "a#7", "/w/a-7", ["claude"], "do it");
        Assert.Equal(["do", "tab.new", "--name", "a#7", "--space", "sp1", "--folder", "/w/a-7", "--argv", "[\"claude\"]", "--task", "do it", "--focus", "false"], args);
    }

    [Fact]
    public void A_space_is_found_by_its_name_whatever_the_case()
    {
        const string ls = """{"spaces":[{"id":"sp1","name":"eval"},{"id":"sp2","name":"OSS"}],"recent":[]}""";
        Assert.Equal("sp2", HerdrTabs.FindSpace(ls, " oss "));
        Assert.Null(HerdrTabs.FindSpace(ls, "none"));
    }

    [Fact]
    public void The_tab_id_is_read_from_the_reply_and_a_reply_without_one_is_no_error()
    {
        Assert.Equal("tb1", HerdrTabs.TabIdOf("""{"tab":"tb1","terminal":"t9"}"""));
        Assert.Null(HerdrTabs.TabIdOf("""{"terminal":"t9"}"""));
        Assert.Null(HerdrTabs.TabIdOf("not json"));
    }

    [Fact]
    public void A_tab_is_named_after_the_repo_and_the_issue()
    {
        Assert.Equal("a#7", HerdrTabs.TabName("o/a", 7));
    }

    [Fact]
    public void Only_the_sessions_of_a_herdr_profile_count_against_its_limit()
    {
        var profile = Profile();
        var sessions = new[]
        {
            new CloudDoc { Herdr = true, ProfileId = "a" },
            new CloudDoc { Herdr = true, ProfileId = "b" },
            new CloudDoc { Managed = true, ProfileId = "a" },
        };
        Assert.Equal(1, ManagedAgents.HerdrCount(profile, sessions));
    }

    [Fact]
    public void A_herdr_space_cannot_be_combined_with_a_host()
    {
        var profile = new OssOrchestrator.Web.Data.AgentProfileDoc
        {
            Name = "w",
            Pwd = "/srv/w",
            Repo = "o/a",
            Host = "vps",
            RepoFolder = "/srv/a",
            HerdrSpace = "OSS",
        };
        Assert.NotNull(OssOrchestrator.Web.Data.AgentProfileDoc.Validate(profile));
        profile.Host = null;
        profile.RepoFolder = null;
        Assert.Null(OssOrchestrator.Web.Data.AgentProfileDoc.Validate(profile));
    }
}
