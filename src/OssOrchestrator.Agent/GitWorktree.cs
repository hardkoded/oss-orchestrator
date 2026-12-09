using System.Diagnostics;

namespace OssOrchestrator.Agent;

/// <summary>
/// The worktrees of managed local sessions. The orchestrator creates one per session under the profile's folder,
/// on branch fix/&lt;issue&gt; from the latest main, and removes it when the session ends for good.
/// </summary>
public static class GitWorktree
{
    /// <summary>Where a session's worktree goes: &lt;pwd&gt;/&lt;repo short name&gt;-&lt;issue&gt;, with the pwd as this machine knows it.</summary>
    public static string PathFor(string pwd, string repo, int issue)
    {
        var shortName = repo[(repo.IndexOf('/') + 1)..];
        return Path.Combine(RepoPaths.Normalize(pwd), $"{shortName}-{issue}");
    }

    /// <summary>The branch a managed session works on. The first number in the name links the PR to the issue.</summary>
    public static string BranchFor(int issue) => $"fix/{issue}";

    /// <summary>
    /// Creates the worktree on its branch from origin/main (after a best-effort fetch), or from the folder's HEAD
    /// when main cannot be read. Fails without touching anything when the path already exists.
    /// </summary>
    public static async Task<(bool Ok, string Error)> AddAsync(string folder, string pwd, string repo, int issue, CancellationToken ct)
    {
        var path = PathFor(pwd, repo, issue);
        if (Directory.Exists(path)) return (false, $"worktree path already exists: {path}");
        if (!Directory.Exists(RepoPaths.Normalize(pwd))) return (false, $"worktree folder does not exist: {RepoPaths.Normalize(pwd)}");
        await RunAsync(folder, ct, "fetch", "origin", "main");
        var fromMain = (await RunAsync(folder, ct, "rev-parse", "--verify", "-q", "origin/main")).ExitCode == 0;
        var branch = BranchFor(issue);
        var hasBranch = (await RunAsync(folder, ct, "branch", "--list", branch)).ExitCode == 0
            && (await RunAsync(folder, ct, "rev-parse", "--verify", "-q", $"refs/heads/{branch}")).ExitCode == 0;
        var args = new List<string> { "worktree", "add" };
        if (!hasBranch) args.AddRange(["-b", branch]);
        args.Add(path);
        args.Add(fromMain && !hasBranch ? "origin/main" : hasBranch ? branch : "HEAD");
        var result = await RunAsync(folder, ct, args.ToArray());
        return result.ExitCode == 0 ? (true, "") : (false, result.Error.Trim());
    }

    /// <summary>
    /// Removes the worktree (even with unpushed changes in it: the session is over). With
    /// <paramref name="deleteBranch"/>, the session's branch is deleted too; used when its PR is finished.
    /// </summary>
    public static async Task RemoveAsync(string folder, string path, int issue, bool deleteBranch, CancellationToken ct)
    {
        path = RepoPaths.Normalize(path);
        var removed = await RunAsync(folder, ct, "worktree", "remove", "--force", path);
        if (removed.ExitCode != 0 && Directory.Exists(path))
        {
            try { Directory.Delete(path, recursive: true); }
            catch (Exception) { /* the prune below forgets the registration either way */ }
        }
        await RunAsync(folder, ct, "worktree", "prune");
        if (deleteBranch) await RunAsync(folder, ct, "branch", "-D", BranchFor(issue));
    }

    private static async Task<(int ExitCode, string Error)> RunAsync(string folder, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("git did not start");
        var stderr = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, stderr);
    }
}
