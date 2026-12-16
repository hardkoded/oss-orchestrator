using System.ComponentModel;
using System.Text.Json;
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
    /// <summary>One claim at a time, so two agents never get the same issue.</summary>
    public SemaphoreSlim Claims { get; } = new(1, 1);
    /// <summary>A tool or a pass reads, changes and saves the local sessions only while it holds this. It is never held for a pass.</summary>
    public SemaphoreSlim Local { get; } = new(1, 1);

    /// <summary>Ends the sessions of local agents.</summary>
    public async Task ForgetAsync(params string[] keys)
    {
        await Local.WaitAsync();
        try
        {
            var doc = await Store.LoadLocalAsync();
            if (keys.Count(doc.Sessions.Remove) > 0) await Store.SaveLocalAsync(doc);
        }
        finally { Local.Release(); }
    }

    /// <summary>Keeps a message for a local agent until it asks. False when it is already kept, null when the session is gone.</summary>
    public async Task<bool?> AddMessageAsync(string key, string text)
    {
        await Local.WaitAsync();
        try
        {
            var doc = await Store.LoadLocalAsync();
            if (!doc.Sessions.TryGetValue(key, out var session)) return null;
            if (session.Messages.Contains(text)) return false;
            session.Messages.Add(text);
            await Store.SaveLocalAsync(doc);
            return true;
        }
        finally { Local.Release(); }
    }

    /// <summary>
    /// Claims a free issue for a local session and saves that session. <paramref name="session"/> builds the session
    /// document for the picked issue. Null when no issue is free. The caller holds <see cref="Claims"/> and has
    /// registered the repo folder with <see cref="GhEnv"/>, as the MCP tools and the passes do.
    /// </summary>
    public async Task<int?> ClaimAsync(RepoDoc settings, int? only, Func<int, CloudDoc> session, CancellationToken ct)
    {
        var issues = await GitHub.OpenIssuesAsync(new RepoSettings(settings.Repo, settings.Folder, settings.Paused, settings.Auto), ct);
        issues = await GitHub.WithPriorityTimesAsync(settings, issues, Log, ct);
        // A pass ends the session of an issue with a merged or closed PR, so such an issue cannot be claimed.
        var finished = await GitHub.FinishedPrsByIssueAsync(settings.Folder, ct);
        issues = issues.Where(i => !finished.ContainsKey(i.Number)).ToList();
        var now = DateTimeOffset.UtcNow;
        if (LocalWork.Pick(settings, issues, only, now.ToUnixTimeMilliseconds()) is not int n) return null;
        try { await Brief.SyncReferenceAsync(settings.Repo, ct); }
        catch (Exception e) { await Log.WriteLineAsync($"{DateTime.Now:T} could not sync the reference fork for {settings.Repo}: {e.Message}"); }
        await IssueLabels.MarkInProgressAsync(settings.Folder, n, ct);
        try
        {
            await Local.WaitAsync(ct);
            try
            {
                var local = await Store.LoadLocalAsync();
                local.Sessions[LocalDoc.Key(settings.Repo, n)] = session(n);
                await Store.SaveLocalAsync(local);
            }
            finally { Local.Release(); }
        }
        catch
        {
            // Without a saved session nothing would ever free the label.
            await IssueLabels.RemoveInProgressAsync(settings.Folder, n, CancellationToken.None);
            throw;
        }
        Changed();
        await Log.WriteLineAsync($"{DateTime.Now:T} claimed {settings.Repo}#{n} for a local session");
        return n;
    }

    public void Changed() => Interlocked.Exchange(ref _changed, 1);

    /// <summary>True once after a tool changed something, so the next pass starts right away.</summary>
    public bool TakeChanged() => Interlocked.Exchange(ref _changed, 0) == 1;
}

public enum LocalStatus { working, blocked }

/// <summary>The tools a local agent calls. They never wait for a pass: the sessions live in their own document.</summary>
[McpServerToolType]
public sealed class OrcTools(OrcContext orc)
{
    [McpServerTool(Name = "claim_issue"), Description("Claims a free issue of a repo for this session and returns the prompt to work on it. Follow that prompt.")]
    public Task<string> ClaimIssueAsync(
        [Description("owner/name")] string repo,
        [Description("The issue to claim. Leave out to get the next free one.")] int? issue = null,
        CancellationToken ct = default) =>
        GuardAsync(async () =>
        {
            await orc.Claims.WaitAsync(ct);
            try
            {
                var settings = await OpenAsync(repo, ct, withSessions: true);
                var created = DateTimeOffset.UtcNow;
                if (await orc.ClaimAsync(settings, issue,
                        n => new CloudDoc { Id = $"local-{Guid.NewGuid():N}", Local = true, CreatedAt = created }, ct) is not int n)
                    return issue is null
                        ? $"No free issue in {repo}. Nothing was claimed."
                        : throw new McpException($"{repo}#{issue} is not free: it is closed, paused, ignored, assigned, parked, in progress, already has a session or a merged or closed PR, or was started in the last 15 minutes.");
                return LocalWork.Prompt(settings, n);
            }
            finally { orc.Claims.Release(); }
        });

    [McpServerTool(Name = "report_needs_answer"), Description("Tells the user that this session waits for an answer. Call it before you ask the question in the session.")]
    public Task<string> ReportNeedsAnswerAsync(
        [Description("owner/name")] string repo,
        int issue,
        [Description("One short sentence.")] string question,
        string[] options,
        string? recommendation = null,
        CancellationToken ct = default) =>
        RunSessionAsync(repo, issue, ct, async (settings, session) =>
        {
            session.Question = LocalWork.Question(question, options, recommendation);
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
        RunSessionAsync(repo, issue, ct, async (settings, session) =>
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
            orc.Changed();
            return $"{repo}#{issue} is {status}.";
        });

    [McpServerTool(Name = "get_messages"), Description("Returns the new messages of the orchestrator for this session (red build, conflict, new comments, blockers done) and removes them. Always pass repo and issue.")]
    public Task<string> GetMessagesAsync(
        [Description("owner/name")] string? repo = null,
        [Description("The issue number of this session.")] int? issue = null,
        CancellationToken ct = default)
    {
        // Both are optional only so that a missing one gives a hint instead of the SDK's argument error. The hint is a result, not an error, so it is not logged as a failure.
        if (repo is null || issue is null)
            return Task.FromResult(
                "get_messages needs the repo (owner/name) and the issue number of your session, for example repo \"o/a\" and issue 7. They are the ones you used with claim_issue. Call it again with both.");
        // A worker polls until its PR is merged, and the pass that sees the merge ends the session first. So this is no error.
        return RunSessionAsync(repo, issue.Value, ct, (_, session) =>
        {
            if (session.Messages.Count == 0) return Task.FromResult("No new messages.");
            var text = string.Join("\n", session.Messages);
            session.Messages.Clear();
            return Task.FromResult(text);
        },
        ended: $"{repo}#{issue} has no local session. It ends when the PR is merged or closed, the issue is closed or the user parks it. " +
            "Check them, then stop calling get_messages. If the PR is merged or closed, remove your worktree. If you never claimed it, check the number.");
    }

    /// <summary>Runs an action on the local session of an issue and saves the session when the action changed it.</summary>
    private Task<string> RunSessionAsync(string repo, int issue, CancellationToken ct, Func<RepoDoc, CloudDoc, Task<string>> action, string? ended = null) =>
        GuardAsync(async () =>
        {
            var settings = await OpenAsync(repo, ct);
            await orc.Local.WaitAsync(ct);
            try
            {
                var local = await orc.Store.LoadLocalAsync();
                if (!local.Sessions.TryGetValue(LocalDoc.Key(settings.Repo, issue), out var session))
                    return ended ?? throw new McpException($"{repo}#{issue} has no local session. Claim it with claim_issue first.");
                var before = JsonSerializer.Serialize(session);
                var result = await action(settings, session);
                if (JsonSerializer.Serialize(session) != before) await orc.Store.SaveLocalAsync(local);
                return result;
            }
            finally { orc.Local.Release(); }
        });

    /// <summary>Reads the config, which only a pass changes, and finds the repo. A claim also needs the local sessions in it.</summary>
    private async Task<RepoDoc> OpenAsync(string repo, CancellationToken ct, bool withSessions = false)
    {
        if (orc.DryRun) throw new McpException("The orchestrator runs in dry run, so it changes nothing. Set ORC_DRY_RUN=false.");
        var config = await orc.Store.LoadConfigAsync(orc.PanelRepos);
        ct.ThrowIfCancellationRequested();
        GhEnv.Register(config);
        var settings = config.Repos.FirstOrDefault(r => r.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"unknown repo {repo}. Known: {string.Join(", ", config.Repos.Select(r => r.Repo))}");
        if (withSessions) (await orc.Store.LoadLocalAsync()).Attach(config);   // so a claim skips an issue another local agent has
        return settings;
    }

    /// <summary>The SDK hides the message of any exception but McpException.</summary>
    private static async Task<string> GuardAsync(Func<Task<string>> action)
    {
        try { return await action(); }
        catch (InvalidOperationException e) { throw new McpException(e.Message); }
    }
}
