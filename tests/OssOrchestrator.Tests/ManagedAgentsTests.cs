using System.Diagnostics;
using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class ManagedAgentsTests
{
    private static RepoDoc Repo() => new() { Repo = "o/a", Folder = "/nowhere/a" };

    [Fact]
    public void Moves_queued_for_local_run_the_longest_waiting_first()
    {
        var repo = Repo();
        var at = DateTimeOffset.UtcNow;
        repo.Cloud["1"] = new CloudDoc { LocalQueuedAt = at };
        repo.Cloud["2"] = new CloudDoc { LocalQueuedAt = at.AddMinutes(-5) };
        repo.Cloud["3"] = new CloudDoc();
        repo.Cloud["4"] = new CloudDoc { Local = true, LocalQueuedAt = at };

        var queued = ManagedAgents.QueuedForLocal(new ConfigDoc { Repos = [repo] });

        Assert.Equal([2, 1], queued.Select(q => q.Issue));
    }

    [Fact]
    public void An_opencode_profile_defaults_to_the_free_deepseek_model_and_launches_acp_only()
    {
        var profile = new AgentProfileDoc { Agent = "opencode" };
        Assert.True(AgentBackend.IsOpenCode(profile));
        Assert.Equal("opencode", AgentBackend.Name(profile));
        Assert.Equal("opencode/deepseek-v4.1-flash-free", AgentBackend.OpenCodeModel(profile));
        Assert.Equal(["acp"], AgentBackend.Args(profile));

        profile.Model = " opencode/other ";
        Assert.Equal("opencode/other", AgentBackend.OpenCodeModel(profile));

        var fx = new AgentProfileDoc { Model = "m", Provider = "p", Effort = "high", PermissionMode = "auto" };
        Assert.False(AgentBackend.IsOpenCode(fx));
        Assert.Equal(["acp", "--model", "m", "--provider", "p", "--effort", "high", "--permission-mode", "auto"], AgentBackend.Args(fx));
    }

    [Fact]
    public void A_profile_is_full_at_its_live_session_limit()
    {
        var profile = new AgentProfileDoc { Id = "p", MaxLiveSessions = 2 };
        var mine = new CloudDoc { Managed = true, ProfileId = "p" };
        var other = new CloudDoc { Managed = true, ProfileId = "q" };

        Assert.True(ManagedAgents.HasFreeSlot(profile, [mine, other]));
        Assert.False(ManagedAgents.HasFreeSlot(profile, [mine, mine]));
    }

    [Theory]
    [InlineData("to_local", "queued o/a #3 for local: no free slot", true)]
    [InlineData("message", "queued message for o/a #3", false)]
    public void Only_a_move_to_local_shows_as_queued(string type, string result, bool expected) =>
        Assert.Equal(expected, OssOrchestrator.Web.Activity.Queued(new OssOrchestrator.Web.Data.CommandDoc { Type = type, Result = result }));

    [Fact]
    public void A_managed_prompt_works_in_the_given_worktree()
    {
        var prompt = LocalWork.Prompt(Repo(), 12, "/tmp/wts/a-12");

        Assert.Contains("work in the git worktree at /tmp/wts/a-12, on the branch fix/12", prompt);
        Assert.Contains("The orchestrator removes this worktree after that.", prompt);
        Assert.DoesNotContain("your own git worktree", prompt);
        Assert.DoesNotContain("{{", prompt);
    }

    [Fact]
    public void The_plain_prompt_still_asks_for_its_own_worktree()
    {
        var prompt = LocalWork.Prompt(Repo(), 12);

        Assert.Contains("work in your own git worktree of /nowhere/a", prompt);
        Assert.Contains("You never merge a PR.", prompt);
        Assert.Contains("gh pr comment PR --repo o/a --body '<!-- orc:ready-to-merge SHA -->'", prompt);
        Assert.DoesNotContain("gh pr merge", prompt);
    }

    [Fact]
    public void A_windows_source_folder_becomes_the_mac_code_folder()
    {
        var home = Directory.CreateTempSubdirectory("orc-home-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "Code"));
            Assert.Equal(Path.Combine(home, "Code", "hardkoded", "e2e-dotnet"),
                RepoPaths.Normalize(@"C:\Source\hardkoded\e2e-dotnet", home));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Theory]
    [InlineData("/Users/me/Code/hardkoded/e2e-dotnet", "hardkoded/e2e-dotnet")]
    [InlineData("/home/me/Code/hardkoded/e2e-dotnet", "hardkoded/e2e-dotnet")]
    [InlineData("/Users/me/Code", "")]
    public void Another_users_code_folder_becomes_this_users_code_folder(string stored, string tail)
    {
        var home = Directory.CreateTempSubdirectory("orc-home-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "Code"));
            var expected = tail.Length == 0 ? Path.Combine(home, "Code") : Path.Combine(home, "Code", tail);
            Assert.Equal(expected, RepoPaths.Normalize(stored, home));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void A_path_under_this_users_code_folder_or_outside_any_code_folder_stays()
    {
        var home = Directory.CreateTempSubdirectory("orc-home-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "Code"));
            var own = Path.Combine(home, "Code", "a");
            Assert.Equal(own, RepoPaths.Normalize(own, home));
            Assert.Equal("/Users/me/Documents/a", RepoPaths.Normalize("/Users/me/Documents/a", home));
            Assert.Equal("/Users/me/Codex/a", RepoPaths.Normalize("/Users/me/Codex/a", home));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void Another_users_code_folder_stays_when_no_code_folder_exists_here()
    {
        var home = Directory.CreateTempSubdirectory("orc-home-").FullName;
        try { Assert.Equal("/Users/me/Code/a", RepoPaths.Normalize("/Users/me/Code/a", home)); }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Fact]
    public void A_windows_source_folder_stays_when_no_code_folder_exists_here()
    {
        var home = Directory.CreateTempSubdirectory("orc-home-").FullName;
        try
        {
            var normalized = RepoPaths.Normalize(@"C:\Source\hardkoded\e2e-dotnet", home);
            Assert.Equal("C:/Source/hardkoded/e2e-dotnet", normalized.Replace('\\', '/'));
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    [Theory]
    [InlineData(false, 14, 0, StuckAction.None)]
    [InlineData(false, 15, 0, StuckAction.Nudge)]
    [InlineData(false, 15, 2, StuckAction.Nudge)]
    [InlineData(false, 15, 3, StuckAction.Move)]
    [InlineData(false, 14, 3, StuckAction.None)]
    [InlineData(true, 60, 0, StuckAction.None)]
    [InlineData(true, 60, 3, StuckAction.None)]
    public void A_silent_session_is_nudged_three_times_then_moved(bool waits, int silentMinutes, int nudges, StuckAction expected) =>
        Assert.Equal(expected, ManagedAgents.CheckStuck(waits, TimeSpan.FromMinutes(silentMinutes), nudges));

    [Theory]
    [InlineData("blocked", null, false, false, true)]
    [InlineData("waiting", null, false, false, true)]
    [InlineData("cloud", null, false, false, false)]
    [InlineData("cloud", "building", true, false, true)]
    [InlineData("cloud", "ready", false, false, true)]
    [InlineData("cloud", "ready", true, false, false)]
    [InlineData("cloud", "failed", false, true, true)]
    [InlineData("cloud", "failed", false, false, false)]
    public void A_session_is_quiet_for_a_reason_only_while_something_is_pending(string status, string? prStatus, bool draft, bool checksRunning, bool expected)
    {
        var pr = prStatus is null ? null : new PrInfo(1, "url", 12, draft, "MERGEABLE", prStatus, ChecksRunning: checksRunning);

        Assert.Equal(expected, ManagedAgents.HasSomethingToWaitFor(status, pr));
    }

    [Fact]
    public void Only_a_linked_worktree_is_reused_for_a_branch()
    {
        var list = "worktree /code/a\nHEAD 1\nbranch refs/heads/fix/7\n\nworktree /wts/a-12\nHEAD 2\nbranch refs/heads/fix/12\n\nworktree /wts/a-120\nHEAD 3\nbranch refs/heads/fix/120\n";

        Assert.Equal("/wts/a-12", GitWorktree.LinkedWorktreeOf(list, "fix/12"));
        Assert.Null(GitWorktree.LinkedWorktreeOf(list, "fix/7"));   // the clone itself is never deleted
        Assert.Null(GitWorktree.LinkedWorktreeOf(list, "fix/1"));
    }

    [Theory]
    [InlineData("agent_message_chunk", true)]
    [InlineData("agent_thought_chunk", true)]
    [InlineData("tool_call", true)]
    [InlineData("tool_call_update", true)]
    [InlineData("user_message_chunk", false)]
    [InlineData("usage_update", false)]
    [InlineData(null, false)]
    public void Only_the_output_of_the_agent_shows_it_works(string? kind, bool expected) =>
        Assert.Equal(expected, ManagedAgents.IsAgentOutput(kind));

    [Fact]
    public void A_handover_keeps_the_work_and_the_pr_of_the_earlier_session()
    {
        var note = CloudSessions.HandoverNote(12);

        Assert.Contains("fix/12", note);
        Assert.Contains("do not open a second PR", note);
    }

    [Fact]
    public void A_handover_names_the_open_pr_when_there_is_one()
    {
        var pr = new PrInfo(34, "https://github.com/o/a/pull/34", 12, false, "MERGEABLE", "success");

        var note = CloudSessions.HandoverNote(12, pr);

        Assert.Contains("#34", note);
        Assert.Contains("https://github.com/o/a/pull/34", note);
        Assert.Contains("Do not open a second PR", note);
        Assert.DoesNotContain("Look for an open PR", note);
    }

    [Fact]
    public void Legacy_call_id_transcript_lines_are_stripped()
    {
        var transcript = "hello\n· call_01a25bfb99c8745ead97c2b7c5958207 completed\n· execute - shell: echo hi\n· call_0123abcdef failed\nworld";
        Assert.Equal("hello\n· execute - shell: echo hi\nworld", ManagedAgents.StripLegacyToolLines(transcript));
    }

    [Fact]
    public void Worktree_paths_and_branches_are_named_by_repo_and_issue()
    {
        Assert.Equal("/wts/a-12", GitWorktree.PathFor("/wts", "o/a", 12));
        Assert.Equal("fix/12", GitWorktree.BranchFor(12));
    }

    private static async Task GitAsync(string folder, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stderr = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {stderr}");
    }

    [Fact]
    public async Task A_worktree_is_created_on_its_branch_and_removed_after()
    {
        var root = Directory.CreateTempSubdirectory("orc-wt-").FullName;
        try
        {
            var folder = Path.Combine(root, "repo");
            var pwd = Path.Combine(root, "wts");
            Directory.CreateDirectory(folder);
            Directory.CreateDirectory(pwd);
            await GitAsync(folder, "init", "-b", "main");
            await GitAsync(folder, "config", "user.email", "t@example.com");
            await GitAsync(folder, "config", "user.name", "t");
            await File.WriteAllTextAsync(Path.Combine(folder, "f.txt"), "x");
            await GitAsync(folder, "add", ".");
            await GitAsync(folder, "commit", "-m", "one");

            var target = new HostTarget(null, folder);
            var (ok, error) = await GitWorktree.AddAsync(target, pwd, "o/a", 7, CancellationToken.None);
            Assert.True(ok, error);
            var path = GitWorktree.PathFor(pwd, "o/a", 7);
            Assert.True(Directory.Exists(path));
            Assert.True(File.Exists(Path.Combine(path, "f.txt")));

            var (againOk, againError) = await GitWorktree.AddAsync(target, pwd, "o/a", 7, CancellationToken.None);
            Assert.False(againOk);
            Assert.Contains("already exists", againError);

            await GitWorktree.RemoveAsync(target, path, 7, deleteBranch: true, CancellationToken.None);
            Assert.False(Directory.Exists(path));
            var branches = new ProcessStartInfo("git", "branch --list fix/7") { RedirectStandardOutput = true, WorkingDirectory = folder };
            using var list = Process.Start(branches)!;
            Assert.DoesNotContain("fix/7", await list.StandardOutput.ReadToEndAsync());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_remote_worktree_path_is_joined_with_slashes_never_normalized_here()
    {
        var target = new HostTarget("winbox-wsl", "/home/dario/Code/hardkoded/e2e-dotnet");
        Assert.Equal("/home/dario/worktrees/e2e-dotnet-12", GitWorktree.PathOnHost(target, "/home/dario/worktrees", "hardkoded/e2e-dotnet", 12));
        // A snapshot from the profile: host set means the folder is the host's clone, blank host means here.
        var remote = HostTarget.FromProfile(new AgentProfileDoc { Host = "winbox-wsl", RepoFolder = "/home/dario/Code/hardkoded/e2e-dotnet" }, "/local/e2e-dotnet");
        Assert.Equal("/home/dario/Code/hardkoded/e2e-dotnet", remote.RepoFolder);
        Assert.Equal("winbox-wsl:/home/dario/worktrees", remote.Describe("/home/dario/worktrees"));
        var local = HostTarget.FromProfile(new AgentProfileDoc { RepoFolder = "/ignored" }, "/local/e2e-dotnet");
        Assert.False(local.IsRemote);
        Assert.Equal("/local/e2e-dotnet", local.RepoFolder);
    }

    [Theory]
    [InlineData(0, 1)]    // a profile saved before the count existed: one live session, as before
    [InlineData(-2, 1)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(99, 10)]
    public void The_live_session_limit_is_the_count_clamped_to_1_to_10(int count, int expected) =>
        Assert.Equal(expected, new AgentProfileDoc { MaxLiveSessions = count }.LiveLimit);

    [Fact]
    public void Shell_values_are_single_quoted_for_the_remote_shell()
    {
        Assert.Equal("'plain'", HostTarget.Quote("plain"));
        Assert.Equal("'a b'", HostTarget.Quote("a b"));
        Assert.Equal("'a'\\''b'", HostTarget.Quote("a'b"));
    }

    [Fact]
    public void A_remote_prompt_names_the_clone_on_the_remote_host()
    {
        var prompt = LocalWork.Prompt(Repo(), 12, "/home/dario/worktrees/a-12", "/home/dario/Code/o/a");
        Assert.Contains("The local clone of the repo is in /home/dario/Code/o/a.", prompt);
        Assert.Contains("work in the git worktree at /home/dario/worktrees/a-12", prompt);
        Assert.DoesNotContain("/nowhere/a", prompt);
    }

    [Fact]
    public void Forwarded_mcp_ports_are_allocated_above_the_reserved_range()
    {
        Assert.Equal(15391, ManagedAgents.NextFreePort([]));
        Assert.Equal(15393, ManagedAgents.NextFreePort([15391, 15392]));
        Assert.Equal("http://127.0.0.1:15400/mcp", ManagedAgents.RemoteMcpUrl("http://127.0.0.1:5391/mcp", 15400));
        Assert.Equal("http://127.0.0.1:15400/custom", ManagedAgents.RemoteMcpUrl("http://127.0.0.1:5391/custom", 15400));
        Assert.Null(ManagedAgents.RemoteMcpUrl(null, 15400));
        Assert.Equal("127.0.0.1:15400:127.0.0.1:5391", ManagedAgents.ForwardSpec("http://127.0.0.1:5391/mcp", 15400));
        Assert.Equal("127.0.0.1:15400:127.0.0.1:5391", ManagedAgents.ForwardSpec(null, 15400));
    }
}
