using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Azure.Cosmos;

namespace OssOrchestrator.Agent;

// The database is the source of truth. The agent reads config and pending commands from it and writes
// results back. The Herdr panel's repos.json is only read once, to seed an empty database.

public sealed class RepoDoc
{
    public string Repo { get; set; } = "";
    public string Folder { get; set; } = "";
    public bool Paused { get; set; }
    public bool Auto { get; set; }
    public List<int> Ignored { get; set; } = [];
    public Dictionary<string, long> Launched { get; set; } = [];
    /// <summary>Cloud sessions by issue number, while their issue is open and has no finished PR.</summary>
    public Dictionary<string, CloudDoc> Cloud { get; set; } = [];
}

public sealed class ConfigDoc
{
    public string Id { get; set; } = "config";
    public int MaxTotal { get; set; } = 6;
    /// <summary>Limit on all sessions, freed ones included.</summary>
    public int MaxSessions { get; set; } = 20;
    /// <summary>Tell a worker when its PR has merge conflicts. Off when something else, such as GitHub Copilot, resolves them.</summary>
    public bool ConflictMessages { get; set; } = true;
    /// <summary>Auto-merge waits for Copilot to review the head commit. Off where Copilot does not review every push.</summary>
    public bool CopilotReview { get; set; } = true;
    /// <summary>A local session whose last message contains one of these texts is moved to the cloud. One list for all agents.</summary>
    public List<string> SwitchTexts { get; set; } = OssOrchestrator.Agent.SwitchTexts.Defaults();
    /// <summary>When the user sleeps. See <see cref="SleepSchedule"/>.</summary>
    public SleepDoc Sleep { get; set; } = new();
    public List<RepoDoc> Repos { get; set; } = [];
}

public sealed class CommandDoc
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Repo { get; set; }
    public int? Issue { get; set; }
    public JsonElement? Value { get; set; }
    public bool Processed { get; set; }
    public string? Result { get; set; }
    // Kept as written by the dashboard: the agent saves the whole document when it marks a command processed.
    public DateTimeOffset CreatedAt { get; set; }
    public string? By { get; set; }
}

public sealed class StateDoc
{
    public string Id { get; set; } = "current";
    public DateTimeOffset At { get; set; }
    public bool DryRun { get; set; }
    /// <summary>Sessions that count toward the limit.</summary>
    public int Running { get; set; }
    /// <summary>Sessions parked on a ready or building PR. They do not count toward the limit.</summary>
    public int Ready { get; set; }
    public int MaxTotal { get; set; }
    public List<string> Planned { get; set; } = [];
    public List<RepoStatus> Repos { get; set; } = [];
    public List<SessionStatus> Sessions { get; set; } = [];
    public List<RepoIssues> Issues { get; set; } = [];
    /// <summary>Where local agents reach the MCP server, on the agent's machine. Null when it did not start.</summary>
    public string? McpUrl { get; set; }
    /// <summary>Issues closed in the last 24 hours, across all repos.</summary>
    public int ClosedLast24h { get; set; }
    /// <summary>True while the sleeping schedule applies, as of the last pass.</summary>
    public bool Sleeping { get; set; }
    /// <summary>PRs merged while the user slept that they have not dismissed yet.</summary>
    public List<SleptPr> SleptMerged { get; set; } = [];
}

/// <summary>A PR the agent merged while the user slept. The label on GitHub is the record: dismissing removes it.</summary>
public sealed class SleptPr
{
    public string Repo { get; set; } = "";
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTimeOffset? MergedAt { get; set; }
}

/// <summary>What each worker was last told about its PR, so a red PR is not repeated on every pass (the cloud job keeps no memory between runs).</summary>
public sealed class NudgeDoc
{
    public string Id { get; set; } = "nudges";
    public Dictionary<string, NudgeEntry> Items { get; set; } = [];
    /// <summary>"repo#issue" -> the newest comment by someone else that its worker was already told about.</summary>
    public Dictionary<string, DateTimeOffset> Comments { get; set; } = [];

    /// <summary>
    /// Drops the comment memory of sessions that are no longer listed. A repo whose issue list was not read lists no
    /// session, so it keeps its memory. Without it, the comments made meanwhile would count as already seen.
    /// </summary>
    public void ForgetComments(IReadOnlySet<string> listed, IReadOnlyList<string> unreadRepos)
    {
        foreach (var key in Comments.Keys.Where(k => !listed.Contains(k)
            && !unreadRepos.Any(r => k.StartsWith($"{r}#", StringComparison.Ordinal))).ToList())
            Comments.Remove(key);
    }
}

public sealed class NudgeEntry
{
    public int Pr { get; set; }
    public string Status { get; set; } = "";
    public DateTimeOffset At { get; set; }
}

/// <summary>The totals of all repos at one moment, for the History tab (see OrcDb.HistoryDoc in the web project). Keep them in sync.</summary>
public sealed class HistoryPoint
{
    public DateTimeOffset At { get; set; }
    public int Open { get; set; }
    /// <summary>PRs merged in the 24 hours before <see cref="At"/>.</summary>
    public int Merged24h { get; set; }
    /// <summary>All open sessions. Null for a backfilled point: GitHub does not know it.</summary>
    public int? Sessions { get; set; }
    /// <summary>Sessions that use a work slot. Null for a backfilled point.</summary>
    public int? Running { get; set; }
}

/// <summary>The points of one UTC day, or the backfilled ones.</summary>
public sealed class HistoryDoc
{
    public string Id { get; set; } = "";
    public List<HistoryPoint> Points { get; set; } = [];
}

/// <summary>A GitHub event the web app's webhook recorded (see OrcDb.EventDoc in the web project). Keep them in sync.</summary>
public sealed class EventDoc
{
    public string Repo { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Action { get; set; }
    public int? Number { get; set; }
    /// <summary>True for a pull_request "closed" event whose PR was merged (not closed unmerged). The agent sweeps the repo's PRs for conflicts on that wake.</summary>
    public bool Merged { get; set; }

    /// <summary>"owner/repo type action #number", for the log.</summary>
    public override string ToString() =>
        string.Join(' ', new[] { Repo, Type, Action, Number is int n ? $"#{n}" : null }.Where(x => !string.IsNullOrEmpty(x)));
}

/// <summary>Where the agent stopped reading the events change feed, so a restart neither replays nor loses events.</summary>
public sealed class FeedDoc
{
    public string Id { get; set; } = "feed";
    public string? Token { get; set; }
}

public sealed class RepoStatus
{
    public string Repo { get; set; } = "";
    public bool Paused { get; set; }
    public bool Auto { get; set; }
    public int OpenIssues { get; set; }
    public string? Error { get; set; }
}

/// <summary>A cloud worker session, with the PR its issue opened (if any).</summary>
public sealed class SessionStatus
{
    public string Repo { get; set; } = "";
    public int Issue { get; set; }
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    /// <summary>The issues or PRs of the same repo a waiting worker is blocked by, in the worker's order. Finished ones are left out while another is open.</summary>
    public List<int> Blockers { get; set; } = [];
    public int? PrNumber { get; set; }
    public string? PrUrl { get; set; }
    public bool PrConflict { get; set; }
    /// <summary>GitHub's answer, UNKNOWN while it has none. Kept for a pass that cannot read the PR.</summary>
    public string? PrMergeable { get; set; }
    public bool PrDraft { get; set; }
    /// <summary>pending, building, ready, failed or conflicted.</summary>
    public string PrStatus { get; set; } = "pending";
    /// <summary>The session's id, and the link of a cloud one.</summary>
    public string? CloudSessionId { get; set; }
    public string? CloudSessionUrl { get; set; }
    public bool Local { get; set; }
    /// <summary>What a local agent asked, while it waits for the answer.</summary>
    public string? Question { get; set; }
    /// <summary>The kind of local help the session asked for, while it waits for it.</summary>
    public string? Help { get; set; }
    /// <summary>True while the help request waits for the user's approval.</summary>
    public bool HelpAsking { get; set; }
    /// <summary>True while a cloud session waits for a free local slot.</summary>
    public bool LocalQueued { get; set; }
    /// <summary>Why the queued move to local failed.</summary>
    public string? LocalMoveError { get; set; }
    /// <summary>When the agent launched the session. Null for one it did not launch.</summary>
    public DateTimeOffset? StartedAt { get; set; }
    /// <summary>True for a local session the orchestrator started over ACP. It can be sent to.</summary>
    public bool Managed { get; set; }
    /// <summary>True for a local session the orchestrator opened as an fx tab in the Herdr app. Messages are typed into the tab.</summary>
    public bool Herdr { get; set; }
    /// <summary>The local agent profile that owns a managed session.</summary>
    public string? ProfileId { get; set; }
    /// <summary>The worktree a managed session works in.</summary>
    public string? Worktree { get; set; }
    /// <summary>The SSH destination a managed session runs on. Null on this machine.</summary>
    public string? Host { get; set; }
    /// <summary>The tail of a managed session's messages and tool activity.</summary>
    public string? Transcript { get; set; }
}

/// <summary>
/// One local agent the orchestrator runs itself, created from the dashboard's Agents tab. The agent reads these
/// documents (ids "agent-…") and keeps up to <see cref="LiveLimit"/> ACP sessions per enabled profile.
/// Mirrored in the web project.
/// </summary>
public sealed class AgentProfileDoc
{
    /// <summary>The opencode model a profile uses when its model is blank.</summary>
    public const string OpenCodeDefaultModel = "opencode/deepseek-v4.1-flash-free";

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The folder under which the profile's worktrees are created: on this machine, or on Host when set.</summary>
    public string Pwd { get; set; } = "";
    /// <summary>The SSH destination of the machine the session runs on (an alias from ~/.ssh/config).
    /// Null or blank runs on this machine.</summary>
    public string? Host { get; set; }
    /// <summary>The clone of the repo on Host, as that machine knows it. Set only with Host.</summary>
    public string? RepoFolder { get; set; }
    /// <summary>The repo ("owner/name") whose issues the profile claims.</summary>
    public string Repo { get; set; } = "";
    /// <summary>The ACP agent: "fx" (default) or "opencode".</summary>
    public string? Agent { get; set; } = "fx";
    /// <summary>The fx model id, or the opencode provider/model id. Empty uses the agent's default.</summary>
    public string? Model { get; set; }
    /// <summary>The fx provider. Opencode carries the provider in <see cref="Model"/>.</summary>
    public string? Provider { get; set; }
    public string? Effort { get; set; }
    /// <summary>ask, auto or full-access. Empty means full-access. Applies to fx only.</summary>
    public string? PermissionMode { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>How many sessions this profile may run at once, each on its own issue and worktree.
    /// Profiles saved before this existed have no value (0), which <see cref="LiveLimit"/> reads as 1.</summary>
    public int MaxLiveSessions { get; set; } = 1;
    /// <summary>The name of a Herdr app space. When set, each session is an fx tab in that space (see HerdrTabs)
    /// instead of a hidden ACP session. Local only: not with Host.</summary>
    public string? HerdrSpace { get; set; }

    /// <summary>The live-session limit to enforce: the profile's count clamped to 1–10, so 1 for older profiles.</summary>
    public int LiveLimit => Math.Clamp(MaxLiveSessions, 1, 10);
}

public sealed class RepoIssues
{
    public string Repo { get; set; } = "";
    public List<IssueStatus> Items { get; set; } = [];
}

public sealed class IssueStatus
{
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public bool Assigned { get; set; }
    public bool InProgress { get; set; }
    public bool Blocked { get; set; }
    public bool Ignored { get; set; }
    public bool TopPriority { get; set; }
    public DateTimeOffset? PrioritySince { get; set; }
}

/// <summary>
/// The sessions of local agents, by "owner/name#issue". The MCP tools own this document, so they never wait for a pass,
/// which saves the whole config. The config never holds them: a pass attaches them to its repos in memory.
/// </summary>
public sealed class LocalDoc
{
    public string Id { get; set; } = "local";
    public Dictionary<string, CloudDoc> Sessions { get; set; } = [];

    public static string Key(string repo, int issue) => $"{repo}#{issue}";

    /// <summary>Puts the sessions into the repos' Cloud maps. A local session an older agent saved in the config moves here. True when one did.</summary>
    public bool Attach(ConfigDoc config)
    {
        var moved = false;
        foreach (var repo in config.Repos)
        {
            foreach (var (issue, session) in repo.Cloud.Where(kv => kv.Value.Local).ToList())
                moved |= Sessions.TryAdd(Key(repo.Repo, int.Parse(issue)), session);
            foreach (var (key, session) in Sessions.Where(kv => kv.Key.StartsWith(repo.Repo + "#", StringComparison.Ordinal)))
                repo.Cloud[key[(repo.Repo.Length + 1)..]] = session;
        }
        return moved;
    }
}

/// <summary>The config document, which the passes read and save, and the local sessions, which the MCP tools read and save.</summary>
public interface IConfigStore
{
    Task<ConfigDoc> LoadConfigAsync(string panelReposPath);
    Task SaveConfigAsync(ConfigDoc doc);
    Task<LocalDoc> LoadLocalAsync();
    Task SaveLocalAsync(LocalDoc doc);
}

public sealed class DbStore(Container config, Container commands, Container state, Container events) : IConfigStore, ITelegramStore
{
    public static DbStore Connect(string endpoint, string key)
    {
        var client = new CosmosClient(endpoint, key, new CosmosClientOptions
        {
            // Direct mode needs the 16xxx ports, which some networks block. Gateway uses HTTPS on 443 only.
            ConnectionMode = ConnectionMode.Gateway,
            UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
        });
        var db = client.GetDatabase("orc");
        return new DbStore(db.GetContainer("config"), db.GetContainer("commands"), db.GetContainer("state"), db.GetContainer("events"));
    }

    public async Task<ConfigDoc> LoadConfigAsync(string panelReposPath)
    {
        ConfigDoc loaded;
        try
        {
            loaded = (await config.ReadItemAsync<ConfigDoc>("config", new PartitionKey("config"))).Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // First run: seed the database once from the panel's repos.json, then the database owns it.
            loaded = SeedFromPanel(panelReposPath);
            await config.UpsertItemAsync(loaded, new PartitionKey(loaded.Id));
        }
        // Folders seeded on another machine (Windows C:\Source\…) are rewritten to this machine's paths once.
        var changed = false;
        foreach (var repo in loaded.Repos)
        {
            var folder = RepoPaths.Normalize(repo.Folder);
            if (folder != repo.Folder) { repo.Folder = folder; changed = true; }
        }
        if (changed) await SaveConfigAsync(loaded);
        return loaded;
    }

    /// <summary>Saves the config without the local sessions a pass attached: those live in the local document.</summary>
    public async Task SaveConfigAsync(ConfigDoc doc)
    {
        var local = doc.Repos.SelectMany(r => r.Cloud.Where(kv => kv.Value.Local).Select(kv => (r, kv.Key, kv.Value))).ToList();
        foreach (var (repo, issue, _) in local) repo.Cloud.Remove(issue);
        try { await Retry.WriteAsync(() => config.UpsertItemAsync(doc, new PartitionKey(doc.Id))); }
        finally { foreach (var (repo, issue, session) in local) repo.Cloud[issue] = session; }
    }

    public async Task<LocalDoc> LoadLocalAsync()
    {
        try
        {
            return (await config.ReadItemAsync<LocalDoc>("local", new PartitionKey("local"))).Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return new LocalDoc();
        }
    }

    public Task SaveLocalAsync(LocalDoc doc) => Retry.WriteAsync(() => config.UpsertItemAsync(doc, new PartitionKey(doc.Id)));

    /// <summary>The local agent profiles the dashboard manages ("agent-…" documents in the config container).</summary>
    public async Task<List<AgentProfileDoc>> LoadAgentProfilesAsync()
    {
        var result = new List<AgentProfileDoc>();
        var query = config.GetItemQueryIterator<AgentProfileDoc>(
            new QueryDefinition("SELECT * FROM c WHERE STARTSWITH(c.id, 'agent-') ORDER BY c.name"));
        while (query.HasMoreResults) result.AddRange(await query.ReadNextAsync());
        return result;
    }

    /// <summary>Turns a profile off. Only that field is written, so an edit made in the dashboard meanwhile stays.</summary>
    public Task DisableAgentProfileAsync(string id) =>
        config.PatchItemAsync<AgentProfileDoc>(id, new PartitionKey(id), [PatchOperation.Set("/enabled", false)]);

    public async Task<List<CommandDoc>> PendingCommandsAsync()
    {
        var result = new List<CommandDoc>();
        var query = commands.GetItemQueryIterator<CommandDoc>(
            new QueryDefinition("SELECT * FROM c WHERE c.processed = false ORDER BY c.createdAt"));
        while (query.HasMoreResults)
            result.AddRange(await query.ReadNextAsync());
        return result;
    }

    public Task MarkCommandAsync(CommandDoc cmd) => commands.UpsertItemAsync(cmd, new PartitionKey(cmd.Id));

    /// <summary>Queues a command the agent itself received, from Telegram. The dashboard writes its own.</summary>
    public Task QueueCommandAsync(CommandDoc cmd) => Retry.WriteAsync(() => commands.UpsertItemAsync(cmd, new PartitionKey(cmd.Id)));

    public async Task<TelegramDoc> LoadTelegramAsync()
    {
        try
        {
            return (await state.ReadItemAsync<TelegramDoc>("telegram", new PartitionKey("telegram"))).Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return new TelegramDoc();
        }
    }

    public Task SaveTelegramAsync(TelegramDoc doc) => Retry.WriteAsync(() => state.UpsertItemAsync(doc, new PartitionKey(doc.Id)));

    public Task PutStateAsync(StateDoc snapshot) => state.UpsertItemAsync(snapshot, new PartitionKey(snapshot.Id));

    /// <summary>The state the last pass published, or an empty one before the first.</summary>
    public async Task<StateDoc> LoadStateAsync()
    {
        try
        {
            return (await state.ReadItemAsync<StateDoc>("current", new PartitionKey("current"))).Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return new StateDoc();
        }
    }

    public async Task<NudgeDoc> LoadNudgesAsync()
    {
        try
        {
            return (await state.ReadItemAsync<NudgeDoc>("nudges", new PartitionKey("nudges"))).Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return new NudgeDoc();
        }
    }

    public Task SaveNudgesAsync(NudgeDoc doc) => state.UpsertItemAsync(doc, new PartitionKey(doc.Id));

    /// <summary>A history document, or null when it does not exist. Any other failure is thrown, so it is never overwritten.</summary>
    public async Task<HistoryDoc?> LoadHistoryAsync(string id)
    {
        try
        {
            return (await state.ReadItemAsync<HistoryDoc>(id, new PartitionKey(id))).Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task SaveHistoryAsync(HistoryDoc doc) => Retry.WriteAsync(() => state.UpsertItemAsync(doc, new PartitionKey(doc.Id)));

    public async Task<string?> LoadFeedTokenAsync()
    {
        try
        {
            return (await state.ReadItemAsync<FeedDoc>("feed", new PartitionKey("feed"))).Resource.Token;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task SaveFeedTokenAsync(string? token) =>
        Retry.WriteAsync(() => state.UpsertItemAsync(new FeedDoc { Token = token }, new PartitionKey("feed")));

    /// <summary>Reads what the webhook recorded since <paramref name="token"/>. With no token, starts from now.</summary>
    public async Task<(List<EventDoc> Events, string? Token)> ReadEventsAsync(string? token)
    {
        var start = token is null ? ChangeFeedStartFrom.Now() : ChangeFeedStartFrom.ContinuationToken(token);
        using var feed = events.GetChangeFeedIterator<EventDoc>(start, ChangeFeedMode.LatestVersion);
        var seen = new List<EventDoc>();
        while (feed.HasMoreResults)
        {
            var page = await feed.ReadNextAsync();
            token = page.ContinuationToken;
            if (page.StatusCode == HttpStatusCode.NotModified) break;
            seen.AddRange(page);
        }
        return (seen, token);
    }

    private static ConfigDoc SeedFromPanel(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var seeded = new ConfigDoc { MaxTotal = root.TryGetProperty("maxTotal", out var m) ? m.GetInt32() : 6 };
        foreach (var r in root.GetProperty("repos").EnumerateArray())
        {
            var repo = new RepoDoc
            {
                Repo = r.GetProperty("repo").GetString() ?? "",
                Folder = r.GetProperty("folder").GetString() ?? "",
                Paused = r.TryGetProperty("paused", out var p) && p.GetBoolean(),
                Auto = r.TryGetProperty("auto", out var a) && a.GetBoolean(),
            };
            if (r.TryGetProperty("ignored", out var ign))
                repo.Ignored = ign.EnumerateArray().Select(x => x.GetInt32()).ToList();
            if (r.TryGetProperty("launched", out var l))
                foreach (var kv in l.EnumerateObject())
                    repo.Launched[kv.Name] = kv.Value.GetInt64();
            seeded.Repos.Add(repo);
        }
        return seeded;
    }
}

/// <summary>Retries an idempotent write after a transient Cosmos failure. The SDK does not retry a write that timed out.</summary>
public static class Retry
{
    public static async Task WriteAsync(Func<Task> write, int attempts = 3, int delayMs = 1000)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await write();
                return;
            }
            catch (CosmosException e) when (attempt < attempts && e.StatusCode is (HttpStatusCode.RequestTimeout or HttpStatusCode.ServiceUnavailable))
            {
                await Task.Delay(delayMs * attempt);
            }
        }
    }
}
