namespace OssOrchestrator.Agent;

/// <summary>
/// The worktrees of managed local sessions. The orchestrator creates one per session under the profile's folder,
/// on branch fix/&lt;issue&gt; from the latest main, and removes it when the session ends for good. All git runs on
/// the session's target (this machine or a remote host), in that target's clone of the repo.
/// </summary>
public static class GitWorktree
{
    /// <summary>Where a session's worktree goes: &lt;pwd&gt;/&lt;repo short name&gt;-&lt;issue&gt;, with the pwd as this machine knows it.</summary>
    public static string PathFor(string pwd, string repo, int issue)
    {
        var shortName = repo[(repo.IndexOf('/') + 1)..];
        return Path.Combine(RepoPaths.Normalize(pwd), $"{shortName}-{issue}");
    }

    /// <summary>Where a session's worktree goes on its target: joined with the target's separators, never
    /// normalized by this machine (a Windows-seeded path here would rewrite a remote folder into a local one).</summary>
    public static string PathOnHost(HostTarget target, string pwd, string repo, int issue)
    {
        var shortName = repo[(repo.IndexOf('/') + 1)..];
        return target.JoinPath(pwd, $"{shortName}-{issue}");
    }

    /// <summary>The branch a managed session works on. The first number in the name links the PR to the issue.</summary>
    public static string BranchFor(int issue) => $"fix/{issue}";

    /// <summary>The linked worktree that has the issue's branch checked out, or null.</summary>
    public static async Task<string?> FindAsync(HostTarget target, int issue, CancellationToken ct)
    {
        await target.RunAsync(target.RepoFolder, "git", ["worktree", "prune"], ct);
        var list = await target.RunAsync(target.RepoFolder, "git", ["worktree", "list", "--porcelain"], ct);
        return list.ExitCode == 0 ? LinkedWorktreeOf(list.StdOut, BranchFor(issue)) : null;
    }

    /// <summary>Reads "git worktree list --porcelain". The first entry is the clone itself and is never returned:
    /// a session's worktree is deleted when it ends. Pure.</summary>
    public static string? LinkedWorktreeOf(string porcelain, string branch) =>
        porcelain.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(entry => entry.Split('\n'))
            .Where(lines => lines.Contains($"branch refs/heads/{branch}"))
            .Select(lines => lines[0]["worktree ".Length..])
            .FirstOrDefault();

    /// <summary>
    /// Creates the worktree on its branch from origin/main (after a best-effort fetch), or from the folder's HEAD
    /// when main cannot be read. Fails without touching anything when the path already exists.
    /// </summary>
    public static async Task<(bool Ok, string Error)> AddAsync(HostTarget target, string pwd, string repo, int issue, CancellationToken ct)
    {
        var path = PathOnHost(target, pwd, repo, issue);
        var (exists, reachable) = await target.ExistsAsync(path, ct);
        if (!reachable) return (false, $"could not reach {target.Describe(path)}");
        if (exists) return (false, $"worktree path already exists: {target.Describe(path)}");
        var (pwdExists, pwdReachable) = await target.ExistsAsync(pwd, ct);
        if (!pwdReachable) return (false, $"could not reach {target.Describe(pwd)}");
        if (!pwdExists) return (false, $"worktree folder does not exist: {target.Describe(pwd)}");
        var folder = target.RepoFolder;
        await target.RunAsync(folder, "git", ["fetch", "origin", "main"], ct);
        var fromMain = (await target.RunAsync(folder, "git", ["rev-parse", "--verify", "-q", "origin/main"], ct)).ExitCode == 0;
        var branch = BranchFor(issue);
        var hasBranch = (await target.RunAsync(folder, "git", ["branch", "--list", branch], ct)).ExitCode == 0
            && (await target.RunAsync(folder, "git", ["rev-parse", "--verify", "-q", $"refs/heads/{branch}"], ct)).ExitCode == 0;
        var args = new List<string> { "worktree", "add" };
        if (!hasBranch) args.AddRange(["-b", branch]);
        args.Add(path);
        args.Add(fromMain && !hasBranch ? "origin/main" : hasBranch ? branch : "HEAD");
        var result = await target.RunAsync(folder, "git", args, ct);
        return result.ExitCode == 0 ? (true, "") : (false, result.StdErr.Trim());
    }

    /// <summary>
    /// Removes the worktree (even with unpushed changes in it: the session is over). With
    /// <paramref name="deleteBranch"/>, the session's branch is deleted too; used when its PR is finished.
    /// </summary>
    public static async Task RemoveAsync(HostTarget target, string path, int issue, bool deleteBranch, CancellationToken ct)
    {
        if (!target.IsRemote) path = RepoPaths.Normalize(path);
        var folder = target.RepoFolder;
        var removed = await target.RunAsync(folder, "git", ["worktree", "remove", "--force", path], ct);
        if (removed.ExitCode != 0)
        {
            var (exists, _) = await target.ExistsAsync(path, ct);
            if (exists && !target.IsRemote)
            {
                try { Directory.Delete(path, recursive: true); }
                catch (Exception) { /* the prune below forgets the registration either way */ }
            }
            else if (exists)
            {
                await target.RunAsync(null, "rm", ["-rf", path], ct);
            }
        }
        await target.RunAsync(folder, "git", ["worktree", "prune"], ct);
        if (deleteBranch) await target.RunAsync(folder, "git", ["branch", "-D", BranchFor(issue)], ct);
    }
}
