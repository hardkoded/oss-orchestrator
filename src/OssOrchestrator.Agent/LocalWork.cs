namespace OssOrchestrator.Agent;

/// <summary>The rules for sessions of local agents, which reach the orchestrator through its MCP server. Pure, no I/O.</summary>
public static class LocalWork
{
    /// <summary>
    /// The issue a local agent gets, or null when none is free. The order is the planner's. Work slots, max sessions and
    /// Auto do not apply, because the user started the agent. <paramref name="only"/> asks for one issue.
    /// </summary>
    public static int? Pick(RepoDoc repo, IReadOnlyList<IssueInfo> issues, int? only, long nowMs) =>
        Planner.Plan(new PlanInput(
            MaxTotal: 1,
            Running: 0,
            Total: 0,
            MaxSessions: 1,
            Repos: [new RepoSettings(repo.Repo, repo.Folder, repo.Paused, Auto: true)],
            IssuesByRepo: new Dictionary<string, IReadOnlyList<IssueInfo>>
            {
                [repo.Repo] = issues.Where(i => only is null || i.Number == only).ToList(),
            },
            Ignored: repo.Ignored.Concat(repo.Cloud.Keys.Select(int.Parse)).Select(n => $"{repo.Repo}#{n}").ToHashSet(),
            LaunchedAt: repo.Launched.ToDictionary(kv => $"{repo.Repo}#{kv.Key}", kv => kv.Value),
            NowMs: nowMs)).FirstOrDefault()?.Issue;

    /// <summary>
    /// The worker prompt for a claimed issue. With <paramref name="worktree"/>, the session the orchestrator started
    /// already works in that worktree on its branch, so it creates neither and leaves the worktree to the orchestrator.
    /// <paramref name="folder"/> is the clone as the worker's machine knows it (the same repo, on a remote host,
    /// has a different folder there than on the orchestrator's); it defaults to the orchestrator's own folder.
    /// </summary>
    public static string Prompt(RepoDoc repo, int issue, string? worktree = null, string? folder = null)
    {
        var folderPath = folder ?? repo.Folder;
        using var stream = typeof(LocalWork).Assembly.GetManifestResourceStream("worker.md")
            ?? throw new InvalidOperationException("worker.md is not embedded");
        var prompt = new StreamReader(stream).ReadToEnd()
            .Replace("{{repo}}", repo.Repo).Replace("{{folder}}", folderPath).Replace("{{issue}}", issue.ToString());
        if (worktree is null) return prompt;
        return prompt
            .Replace($"work in your own git worktree of {folderPath}, on a new branch named fix/{issue}-short-description from the latest main",
                $"work in the git worktree at {worktree}, on the branch fix/{issue} that the orchestrator already created for you from the latest main")
            .Replace("Remove your worktree after that.", "The orchestrator removes this worktree after that.");
    }

    /// <summary>The question as the dashboard shows it.</summary>
    public static string Question(string question, IReadOnlyList<string> options, string? recommendation)
    {
        var lines = new List<string> { question.Trim() };
        lines.AddRange(options.Select((option, i) => $"{i + 1}. {option.Trim()}"));
        if (!string.IsNullOrWhiteSpace(recommendation)) lines.Add($"Recommended: {recommendation.Trim()}");
        return string.Join('\n', lines);
    }
}
