using OssOrchestrator.Agent;
using OssOrchestrator.Web;
using OssOrchestrator.Web.Data;

namespace OssOrchestrator.Tests;

public class HerdrTabsTests
{
    private static OssOrchestrator.Agent.AgentProfileDoc Profile(string? mode = "full-access", string? model = null, string? effort = null, string? provider = null) =>
        new() { Id = "a", Name = "w", Pwd = "/w", Repo = "o/a", PermissionMode = mode, Model = model, Effort = effort, Provider = provider, HerdrSpace = "OSS" };

    [Fact]
    public void TabCloseArgs_confirms_the_close_of_the_tab()
    {
        Assert.Equal(["do", "tab.close", "--id", "t9", "--confirmed", "true"], HerdrTabs.TabCloseArgs("t9"));
    }

    [Fact]
    public void The_tab_runs_fx_with_the_flags_of_an_acp_session_and_no_acp_subcommand()
    {
        Assert.Equal(["fx", "--model", "gpt", "--provider", "codex", "--effort", "high", "--permission-mode", "auto"],
            HerdrTabs.FxArgv(Profile("auto", " gpt ", "high", "codex")));
    }

    [Fact]
    public void A_blank_or_unknown_mode_is_full_access_like_for_a_managed_session()
    {
        Assert.Equal(["fx", "--permission-mode", "full-access"], HerdrTabs.FxArgv(Profile(null)));
        Assert.Equal(["fx", "--permission-mode", "full-access"], HerdrTabs.FxArgv(Profile("plan")));
        Assert.Equal(["fx", "--permission-mode", "ask"], HerdrTabs.FxArgv(Profile("ask")));
    }

    [Fact]
    public async Task Herdr_tabs_are_fx_only_not_opencode()
    {
        var profile = Profile();
        profile.Agent = "opencode";
        var (ok, error, _) = await HerdrTabs.OpenAsync(profile, "o/a", 7, "/w/a-7", "do it", CancellationToken.None);
        Assert.False(ok);
        Assert.Contains("fx only", error);
    }

    [Fact]
    public void The_tab_opens_unfocused_in_the_space_with_the_worker_prompt()
    {
        var args = HerdrTabs.TabNewArgs("sp1", "a#7", "/w/a-7", ["fx"], "do it");
        Assert.Equal(["do", "tab.new", "--name", "a#7", "--space", "sp1", "--folder", "/w/a-7", "--argv", "[\"fx\"]", "--task", "do it", "--focus", "false"], args);
    }

    [Fact]
    public void A_space_is_found_by_its_name_whatever_the_case()
    {
        const string ls = """{"spaces":[{"id":"sp1","name":"eval"},{"id":"sp2","name":"OSS"}],"recent":[]}""";
        Assert.Equal("sp2", HerdrTabs.FindSpace(ls, " oss "));
        Assert.Null(HerdrTabs.FindSpace(ls, "none"));
    }

    [Fact]
    public void A_space_on_another_machine_is_found_by_machine_slash_name_or_by_id()
    {
        const string ls = """{"spaces":[{"id":"sp1","name":"OSS","machine":null},{"id":"winbox-wsl/sp2","name":"OSS","machine":"winbox-wsl"}]}""";
        Assert.Equal("sp1", HerdrTabs.FindSpace(ls, "OSS"));
        Assert.Equal("winbox-wsl/sp2", HerdrTabs.FindSpace(ls, "winbox-wsl/oss"));
        Assert.Equal("winbox-wsl/sp2", HerdrTabs.FindSpace(ls, "winbox-wsl/sp2"));
        Assert.Null(HerdrTabs.FindSpace(ls, "other/OSS"));
    }

    [Fact]
    public void A_bare_name_prefers_the_local_space_whatever_the_order_and_falls_back_to_another_machine()
    {
        const string both = """{"spaces":[{"id":"winbox-wsl/sp2","name":"OSS","machine":"winbox-wsl"},{"id":"sp1","name":"OSS","machine":null}]}""";
        Assert.Equal("sp1", HerdrTabs.FindSpace(both, "OSS"));
        const string remoteOnly = """{"spaces":[{"id":"winbox-wsl/sp2","name":"OSS","machine":"winbox-wsl"}]}""";
        Assert.Equal("winbox-wsl/sp2", HerdrTabs.FindSpace(remoteOnly, "oss"));
    }

    [Fact]
    public void The_tab_id_is_read_from_the_reply_and_a_reply_without_one_is_no_error()
    {
        Assert.Equal("tb1", HerdrTabs.TabIdOf("""{"tab":"tb1","terminal":"t9"}"""));
        Assert.Null(HerdrTabs.TabIdOf("""{"terminal":"t9"}"""));
        Assert.Null(HerdrTabs.TabIdOf("not json"));
    }

    [Fact]
    public void The_terminal_is_read_from_the_reply_and_a_reply_without_one_is_no_error()
    {
        Assert.Equal("t4s", HerdrTabs.TerminalIdOf("""{"tab":"tb1","terminal":"t4s"}"""));
        Assert.Equal("t4s", HerdrTabs.TerminalIdOf("""{"tab":"tb1","terminal":"winbox-wsl/t4s"}"""));
        Assert.Null(HerdrTabs.TerminalIdOf("""{"tab":"tb1"}"""));
        Assert.Null(HerdrTabs.TerminalIdOf("nope"));
    }

    [Fact]
    public void A_terminal_on_this_machine_is_addressed_by_hc_without_the_machine_prefix()
    {
        Assert.Equal("t3", HerdrTabs.LocalTerminal("winbox-wsl/t3"));
        Assert.Equal("t3", HerdrTabs.LocalTerminal("t3"));
    }

    [Theory]
    [InlineData("""{"state":"live","status":{"app":"fx","state":"done"}}""", HerdrState.Idle)]
    [InlineData("""{"state":"live","status":{"app":"fx","state":"idle"}}""", HerdrState.Idle)]
    [InlineData("""{"state":"live","status":{"app":"fx","state":"working"}}""", HerdrState.Busy)]
    [InlineData("""{"state":"live","status":{"app":"fx","state":"blocked"}}""", HerdrState.Busy)]
    [InlineData("""{"state":"live","status":{"app":"fx","state":"error"}}""", HerdrState.Errored)]
    [InlineData("""{"state":"live","status":null}""", HerdrState.NoAgent)]
    [InlineData("""{"state":"live"}""", HerdrState.NoAgent)]
    [InlineData("""{"state":"starting","status":null}""", HerdrState.Unknown)]
    [InlineData("""{"state":"exited"}""", HerdrState.Gone)]
    [InlineData("""{"state":"finished","status":{"app":"fx","state":"done"}}""", HerdrState.Gone)]
    [InlineData("""{"error":{"kind":"not_found","message":"no terminal \"t9\""}}""", HerdrState.Gone)]
    [InlineData("""{"error":{"kind":"busy","message":"core is restarting"}}""", HerdrState.Unknown)]
    [InlineData("""{"error":"plain text"}""", HerdrState.Unknown)]
    [InlineData("[]", HerdrState.Unknown)]
    [InlineData("""{"state":1}""", HerdrState.Unknown)]
    [InlineData("not json", HerdrState.Unknown)]
    [InlineData("", HerdrState.Unknown)]
    public void A_terminal_is_gone_only_when_hc_says_so_and_unreadable_is_unknown(string json, HerdrState expected)
    {
        Assert.Equal(expected, HerdrTabs.ParseState(json));
    }

    [Fact]
    public void The_reason_a_terminal_is_gone_is_read_from_stderr_where_hc_prints_it()
    {
        const string gone = """{"error":{"kind":"not_found","message":"no terminal"}}""";
        Assert.Equal(HerdrState.Gone, HerdrTabs.StateOf("", gone));
        Assert.Equal(HerdrState.Idle, HerdrTabs.StateOf("""{"state":"live","status":{"state":"done"}}""", ""));
        Assert.Equal(HerdrState.Unknown, HerdrTabs.StateOf("", ""));
    }

    [Fact]
    public void The_terminal_of_a_tab_is_found_in_the_app_listing_for_a_session_opened_before_it_was_saved()
    {
        const string ls = """{"spaces":[{"id":"sp1","name":"OSS","tabs":[{"id":"tb1","name":"a","terminals":[{"terminal":"t7","pane":"p1"}]},{"id":"tb2","name":"b","terminals":[]}]}]}""";
        Assert.Equal("t7", HerdrTabs.TerminalOfTab(ls, "tb1"));
        Assert.Null(HerdrTabs.TerminalOfTab(ls, "tb2"));
        Assert.Null(HerdrTabs.TerminalOfTab(ls, "tb9"));
        Assert.Null(HerdrTabs.TerminalOfTab("nope", "tb1"));
        const string remote = """{"spaces":[{"id":"winbox-wsl/sp1","name":"OSS","tabs":[{"id":"winbox-wsl/tb1","name":"a","terminals":[{"terminal":"winbox-wsl/t7","pane":"p1"}]}]}]}""";
        Assert.Equal("t7", HerdrTabs.TerminalOfTab(remote, "winbox-wsl/tb1"));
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
    public void A_herdr_profile_is_full_when_its_tabs_reach_the_limit()
    {
        var profile = Profile();
        profile.MaxLiveSessions = 2;
        var tab = new CloudDoc { Herdr = true, ProfileId = profile.Id };
        // A managed session left from before the profile got its space takes no tab slot.
        var managed = new CloudDoc { Managed = true, ProfileId = profile.Id };

        Assert.True(ManagedAgents.UsesHerdr(profile));
        Assert.True(ManagedAgents.HasFreeSlot(profile, [tab, managed, managed]));
        Assert.False(ManagedAgents.HasFreeSlot(profile, [tab, tab]));
    }

    [Fact]
    public void A_session_taken_over_by_a_herdr_profile_is_a_tab_session_not_a_managed_one()
    {
        var profile = Profile();
        var session = ManagedAgents.NewHerdrSession(profile, "/work/e2e-dotnet-7");

        // A managed session of a profile with a Herdr space is ended by the next pass, which left the issue without a session.
        Assert.True(session is { Local: true, Herdr: true, Managed: false });
        Assert.Equal(profile.Id, session.ProfileId);
        Assert.Equal("/work/e2e-dotnet-7", session.Worktree);
        Assert.StartsWith("herdr-", session.Id);
        Assert.Equal(1, ManagedAgents.HerdrCount(profile, [session]));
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

public class SwitchTextsTests
{
    [Fact]
    public void Parse_trims_drops_blanks_and_repeats()
    {
        Assert.Equal(["a b", "C"], SwitchTexts.Parse("  a b \n\n C \nA B\r\nc"));
        Assert.Empty(SwitchTexts.Parse(null));
    }

    [Fact]
    public void Parse_cuts_long_lines_and_long_lists()
    {
        Assert.Equal(SwitchTexts.MaxLength, SwitchTexts.Parse(new string('x', 500))[0].Length);
        Assert.Equal(SwitchTexts.MaxTexts, SwitchTexts.Parse(string.Join('\n', Enumerable.Range(0, 80))).Count);
    }

    [Theory]
    [InlineData("Error: the reply reached the OUTPUT limit.", true)]
    [InlineData("all good", false)]
    [InlineData("", false)]
    public void Match_ignores_case(string message, bool matches)
    {
        Assert.Equal(matches ? "The reply reached the output limit" : null, SwitchTexts.Match(message, SwitchTexts.Defaults()));
    }

    [Fact]
    public void Match_skips_blank_texts()
    {
        Assert.Null(SwitchTexts.Match("anything", ["", "  "]));
    }

    [Fact]
    public void LastLines_keeps_the_end_without_blank_lines()
    {
        Assert.Equal("c\nd", SwitchTexts.LastLines("a\n\nb\n  \nc\nd\n", 2));
    }
}
