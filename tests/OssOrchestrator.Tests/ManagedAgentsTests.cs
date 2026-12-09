using System.Diagnostics;
using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class ManagedAgentsTests
{
    private static RepoDoc Repo() => new() { Repo = "o/a", Folder = "/nowhere/a" };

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
            Assert.Equal("/Users/me/Code/hardkoded/e2e-dotnet",
                RepoPaths.Normalize("/Users/me/Code/hardkoded/e2e-dotnet", home));
        }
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
    [InlineData(false, null, 10, 0, true)]
    [InlineData(true, null, 10, 0, false)]
    [InlineData(false, "Which one?", 10, 0, false)]
    [InlineData(false, null, 4, 0, false)]
    [InlineData(false, null, 10, 3, false)]
    public void The_idle_watchdog_only_nudges_quiet_sessions_with_no_question_pending(bool busy, string? question, int idleMinutes, int nudges, bool expected) =>
        Assert.Equal(expected, ManagedAgents.ShouldNudgeIdle(busy, question, TimeSpan.FromMinutes(idleMinutes), nudges));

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

            var (ok, error) = await GitWorktree.AddAsync(folder, pwd, "o/a", 7, CancellationToken.None);
            Assert.True(ok, error);
            var path = GitWorktree.PathFor(pwd, "o/a", 7);
            Assert.True(Directory.Exists(path));
            Assert.True(File.Exists(Path.Combine(path, "f.txt")));

            var (againOk, againError) = await GitWorktree.AddAsync(folder, pwd, "o/a", 7, CancellationToken.None);
            Assert.False(againOk);
            Assert.Contains("already exists", againError);

            await GitWorktree.RemoveAsync(folder, path, 7, deleteBranch: true, CancellationToken.None);
            Assert.False(Directory.Exists(path));
            var branches = new ProcessStartInfo("git", "branch --list fix/7") { RedirectStandardOutput = true, WorkingDirectory = folder };
            using var list = Process.Start(branches)!;
            Assert.DoesNotContain("fix/7", await list.StandardOutput.ReadToEndAsync());
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
