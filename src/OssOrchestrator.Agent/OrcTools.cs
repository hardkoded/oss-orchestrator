using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace OssOrchestrator.Agent;

/// <summary>What the MCP tools share with the agent's passes.</summary>
public sealed class OrcContext(IConfigStore store, string panelRepos, bool dryRun, TextWriter log)
{
    private int _changed;

    public IConfigStore Store { get; } = store;
    public string PanelRepos { get; } = panelRepos;
    public bool DryRun { get; } = dryRun;
    public TextWriter Log { get; } = log;
    public GitHub GitHub { get; } = new();
    /// <summary>A pass and a tool both save the whole config, so only one of them runs at a time.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public void Changed() => Interlocked.Exchange(ref _changed, 1);

    /// <summary>True once after a tool changed something, so the next pass starts right away.</summary>
    public bool TakeChanged() => Interlocked.Exchange(ref _changed, 0) == 1;
}

public enum LocalStatus { working, blocked }

/// <summary>The tools a local agent calls.</summary>
[McpServerToolType]
public sealed class OrcTools(OrcContext orc)
{
    [McpServerTool(Name = "claim_issue"), Description("Claims a free issue of a repo for this session and returns the prompt to work on it. Follow that prompt.")]
    public Task<string> ClaimIssueAsync(
        [Description("owner/name")] string repo,
        [Description("The issue to claim. Leave out to get the next free one.")] int? issue = null,
        CancellationToken ct = default) =>
        RunAsync(repo, ct, async (config, settings) =>
        {
            var issues = await orc.GitHub.OpenIssuesAsync(new RepoSettings(settings.Repo, settings.Folder, settings.Paused, settings.Auto), ct);
            issues = await orc.GitHub.WithPriorityTimesAsync(settings, issues, orc.Log, ct);
            // A pass ends the session of an issue with a merged or closed PR, so such an issue cannot be claimed.
            var finished = await orc.GitHub.FinishedPrsByIssueAsync(settings.Folder, ct);
            issues = issues.Where(i => !finished.ContainsKey(i.Number)).ToList();
            var now = DateTimeOffset.UtcNow;
            if (LocalWork.Pick(settings, issues, issue, now.ToUnixTimeMilliseconds()) is not int n)
                return issue is null
                    ? $"No free issue in {repo}. Nothing was claimed."
                    : throw new McpException($"{repo}#{issue} is not free: it is closed, paused, ignored, assigned, parked, in progress, already has a session or a merged or closed PR, or was started in the last 15 minutes.");
            try { await Brief.SyncReferenceAsync(settings.Repo, ct); }
            catch (Exception e) { await orc.Log.WriteLineAsync($"{DateTime.Now:T} could not sync the reference fork for {settings.Repo}: {e.Message}"); }
            await IssueLabels.MarkInProgressAsync(settings.Folder, n, ct);
            settings.Cloud[n.ToString()] = new CloudDoc { Id = $"local-{Guid.NewGuid():N}", Local = true, CreatedAt = now };
            settings.Launched[n.ToString()] = now.ToUnixTimeMilliseconds();
            try { await orc.Store.SaveConfigAsync(config); }
            catch
            {
                // Without a saved session nothing would ever free the label.
                await IssueLabels.RemoveInProgressAsync(settings.Folder, n, CancellationToken.None);
                throw;
            }
            orc.Changed();
            await orc.Log.WriteLineAsync($"{DateTime.Now:T} a local agent claimed {repo}#{n}");
            return LocalWork.Prompt(settings, n);
        });

    [McpServerTool(Name = "report_needs_answer"), Description("Tells the user that this session waits for an answer. Call it before you ask the question in the session.")]
    public Task<string> ReportNeedsAnswerAsync(
        [Description("owner/name")] string repo,
        int issue,
        [Description("One short sentence.")] string question,
        string[] options,
        string? recommendation = null,
        CancellationToken ct = default) =>
        RunSessionAsync(repo, issue, ct, async (config, settings, session) =>
        {
            session.Question = LocalWork.Question(question, options, recommendation);
            await orc.Store.SaveConfigAsync(config);
            await IssueLabels.MarkNeedsAnswerAsync(settings.Folder, issue, ct);
            orc.Changed();
            return $"{repo}#{issue} is marked as needing an answer. Ask the question here and wait.";
        });

    [McpServerTool(Name = "update_issue_status"), Description("Sets where this session stands: working (the question or the wait is over) or blocked (it waits on other issues or PRs of the repo).")]
    public Task<string> UpdateIssueStatusAsync(
        [Description("owner/name")] string repo,
        int issue,
        LocalStatus status,
        [Description("For blocked: the numbers of every issue or PR of the repo that this one waits on.")] int[]? blockers = null,
        CancellationToken ct = default) =>
        RunSessionAsync(repo, issue, ct, async (config, settings, session) =>
        {
            var waitsOn = (blockers ?? []).Where(n => n > 0 && n != issue).Distinct().ToList();
            if (status == LocalStatus.blocked)
            {
                if (waitsOn.Count == 0) throw new McpException("blocked needs the number of at least one other issue or PR.");
                await IssueLabels.MarkBlockedByAsync(settings.Folder, issue, waitsOn, ct);
            }
            var labels = await orc.GitHub.LabelsAsync(settings.Folder, issue, ct);
            if (labels.Contains(IssueLabels.NeedsAnswer)) await IssueLabels.RemoveNeedsAnswerAsync(settings.Folder, issue, ct);
            if (status == LocalStatus.working && labels.Contains(IssueLabels.WaitingOn))
                await IssueLabels.RemoveWaitingOnAsync(settings.Folder, issue, ct);
            session.Question = null;
            await orc.Store.SaveConfigAsync(config);
            orc.Changed();
            return $"{repo}#{issue} is {status}.";
        });

    [McpServerTool(Name = "get_messages"), Description("Returns the new messages of the orchestrator for this session (red build, conflict, new comments, blockers done) and removes them.")]
    public Task<string> GetMessagesAsync(
        [Description("owner/name")] string repo,
        int issue,
        CancellationToken ct = default) =>
        RunAsync(repo, ct, async (config, settings) =>
        {
            // A worker polls until its PR is merged, and the pass that sees the merge ends the session first. So this is no error.
            if (LocalSession(settings, issue) is not { } session)
                return $"{repo}#{issue} has no local session. It ends when the PR is merged or closed, the issue is closed or the user parks it. " +
                    "Check them, then stop calling get_messages. If the PR is merged or closed, remove your worktree. " +
                    "If you never claimed it, check the number.";
            if (session.Messages.Count == 0) return "No new messages.";
            var text = string.Join("\n", session.Messages);
            session.Messages.Clear();
            await orc.Store.SaveConfigAsync(config);
            return text;
        });

    private Task<string> RunSessionAsync(string repo, int issue, CancellationToken ct, Func<ConfigDoc, RepoDoc, CloudDoc, Task<string>> action) =>
        RunAsync(repo, ct, (config, settings) =>
            LocalSession(settings, issue) is { } session
                ? action(config, settings, session)
                : throw new McpException($"{repo}#{issue} has no local session. Claim it with claim_issue first."));

    private static CloudDoc? LocalSession(RepoDoc settings, int issue) =>
        settings.Cloud.GetValueOrDefault(issue.ToString()) is { Local: true } session ? session : null;

    /// <summary>Runs a tool on a fresh config, never during a pass. The SDK hides the message of any other exception.</summary>
    private async Task<string> RunAsync(string repo, CancellationToken ct, Func<ConfigDoc, RepoDoc, Task<string>> action)
    {
        if (orc.DryRun) throw new McpException("The orchestrator runs in dry run, so it changes nothing. Set ORC_DRY_RUN=false.");
        await orc.Gate.WaitAsync(ct);
        try
        {
            var config = await orc.Store.LoadConfigAsync(orc.PanelRepos);
            GhEnv.Register(config);
            var settings = config.Repos.FirstOrDefault(r => r.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException($"unknown repo {repo}. Known: {string.Join(", ", config.Repos.Select(r => r.Repo))}");
            return await action(config, settings);
        }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
        finally { orc.Gate.Release(); }
    }
}
