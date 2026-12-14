using System.Diagnostics;

namespace OssOrchestrator.Agent;

/// <summary>Runs one help request: a temporary worktree of the branch and a new Claude Code session in it.</summary>
public static class HelpRunner
{
    public static async Task<string> RunAsync(HelpKind kind, string repoFolder, string branch, CancellationToken ct)
    {
        var git = new HostTarget(null, repoFolder);
        var path = Path.Combine(Path.GetTempPath(), "orc-help", Guid.NewGuid().ToString("N"));
        // Its own ref, not FETCH_HEAD: other fetches run in this clone.
        var fetched = $"refs/remotes/origin/{branch}";
        var fetch = await git.RunAsync(repoFolder, "git", ["fetch", "origin", $"+refs/heads/{branch}:{fetched}"], ct);
        if (fetch.ExitCode != 0) return $"Could not fetch the branch: {fetch.StdErr.Trim()}";
        var add = await git.RunAsync(repoFolder, "git", ["worktree", "add", "--detach", path, fetched], ct);
        if (add.ExitCode != 0) return $"Could not create the worktree: {add.StdErr.Trim()}";
        try { return await ClaudeAsync(kind, path, ct); }
        finally { await git.RunAsync(repoFolder, "git", ["worktree", "remove", "--force", path], CancellationToken.None); }
    }

    /// <summary>
    /// The arguments of the helper session. The branch was written by another agent, so its project settings, hooks
    /// and MCP servers are not loaded. Pure.
    /// </summary>
    public static IReadOnlyList<string> Args(HelpKind kind)
    {
        var prompt = $"{kind.Prompt}\n\nAnother agent asked for this help. Your final message is posted as a public GitHub comment for it to read, "
            + "so write what happened and what you saw, with no secrets and no local paths. Do not commit or push.";
        List<string> args = ["-p", prompt, "--permission-mode", "default", "--setting-sources", "user", "--strict-mcp-config"];
        if (kind.AllowedTools.Count > 0) args.AddRange(["--allowedTools", .. kind.AllowedTools]);
        return args;
    }

    private static async Task<string> ClaudeAsync(HelpKind kind, string folder, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("claude")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder,
        };
        foreach (var a in Args(kind)) psi.ArgumentList.Add(a);
        // The orchestrator's own secrets stay with the orchestrator.
        foreach (var name in psi.Environment.Keys.Where(k => k.StartsWith("ORC_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(name);
        psi.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude-personal");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(kind.TimeoutMinutes));
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("claude did not start");
        p.StandardInput.Close();
        try
        {
            var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = p.StandardError.ReadToEndAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            return p.ExitCode == 0 ? output : $"The helper failed (exit {p.ExitCode}).\n\n{output}\n{await stderr}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"The helper did not finish in {kind.TimeoutMinutes} minutes and was stopped.";
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
    }
}
