using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Identity;
using Microsoft.Azure.Cosmos;

namespace OssOrchestrator.Web.Data;

// Same document shapes the agent writes (see src/OssOrchestrator.Agent/DbStore.cs). Keep them in sync.

public sealed class RepoDoc
{
    public string Repo { get; set; } = "";
    public string Folder { get; set; } = "";
    public bool Paused { get; set; }
    public bool Auto { get; set; }
    public List<int> Ignored { get; set; } = [];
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
    public List<string> SwitchTexts { get; set; } = ["The reply reached the output limit"];
    /// <summary>When the user sleeps. Mirrored in the agent project (SleepDoc).</summary>
    public SleepDoc Sleep { get; set; } = new();
    public List<RepoDoc> Repos { get; set; } = [];
}

public sealed class CommandDoc
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Repo { get; set; }
    public int? Issue { get; set; }
    public object? Value { get; set; }
    public bool Processed { get; set; }
    public string? Result { get; set; }
    public string? By { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class StateDoc
{
    public string Id { get; set; } = "current";
    public DateTimeOffset At { get; set; }
    public bool DryRun { get; set; }
    public int Running { get; set; }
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

/// <summary>The hours the user sleeps. Mirrored in the agent project (SleepDoc).</summary>
public sealed class SleepDoc
{
    public bool Enabled { get; set; }
    /// <summary>Days of the week (0 is Sunday) that count as sleeping all day.</summary>
    public List<int> AllDayDays { get; set; } = [6, 0];
    public int NightStart { get; set; } = 18;
    public int NightEnd { get; set; } = 6;
}

/// <summary>A PR the agent merged while the user slept. Mirrored in the agent project.</summary>
public sealed class SleptPr
{
    public string Repo { get; set; } = "";
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTimeOffset? MergedAt { get; set; }
}

public sealed class RepoStatus
{
    public string Repo { get; set; } = "";
    public bool Paused { get; set; }
    public bool Auto { get; set; }
    public int OpenIssues { get; set; }
    public string? Error { get; set; }
}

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
    public bool PrDraft { get; set; }
    /// <summary>pending, building, ready, failed or conflicted.</summary>
    public string PrStatus { get; set; } = "pending";
    public string? CloudSessionId { get; set; }
    public string? CloudSessionUrl { get; set; }
    /// <summary>True for a local agent. It has no link.</summary>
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
    /// <summary>True for a local session the orchestrator opened as an fx tab in the Herdr app. A message is typed into the tab.</summary>
    public bool Herdr { get; set; }
    /// <summary>The local agent profile that owns a managed session.</summary>
    public string? ProfileId { get; set; }
    /// <summary>The worktree a managed session works in.</summary>
    public string? Worktree { get; set; }
    /// <summary>The SSH destination a managed session runs on. Null on the agent's machine.</summary>
    public string? Host { get; set; }
    /// <summary>The tail of a managed session's messages and tool activity.</summary>
    public string? Transcript { get; set; }
}

/// <summary>
/// One local agent the orchestrator runs itself, managed from the dashboard's Agents tab. The agent reads these
/// documents (ids "agent-…") and keeps up to <see cref="MaxLiveSessions"/> ACP sessions per enabled profile.
/// Mirrored in the agent project.
/// </summary>
public sealed class AgentProfileDoc
{
    /// <summary>The opencode model a profile uses when its model is blank.</summary>
    public const string OpenCodeDefaultModel = "opencode/deepseek-v4.1-flash-free";

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The folder under which the profile's worktrees are created: on the agent's machine, or on Host when set.</summary>
    public string Pwd { get; set; } = "";
    /// <summary>The SSH destination of the machine the session runs on (an alias from the agent user's
    /// ~/.ssh/config). Null or blank runs on the agent's machine.</summary>
    public string? Host { get; set; }
    /// <summary>The clone of the repo on Host, as that machine knows it. Set only with Host.</summary>
    public string? RepoFolder { get; set; }
    /// <summary>The repo ("owner/name") whose issues the profile claims.</summary>
    public string Repo { get; set; } = "";
    /// <summary>The ACP agent: "fx" (default) or "opencode".</summary>
    public string? Agent { get; set; } = "fx";
    /// <summary>The fx model id, or the opencode provider/model id. Null uses the agent's default.</summary>
    public string? Model { get; set; }
    /// <summary>The fx provider. Opencode carries the provider in <see cref="Model"/>.</summary>
    public string? Provider { get; set; }
    public string? Effort { get; set; }
    /// <summary>ask, auto or full-access. Applies to fx only.</summary>
    public string PermissionMode { get; set; } = "full-access";
    public bool Enabled { get; set; } = true;
    /// <summary>How many sessions this profile may run at once, each on its own issue and worktree.
    /// Profiles saved before this existed have no value (0), which the agent reads as 1.</summary>
    public int MaxLiveSessions { get; set; } = 1;
    /// <summary>The name of a Herdr app space. When set, each session is an fx tab in that space instead of a hidden ACP session. Local only.</summary>
    public string? HerdrSpace { get; set; }

    /// <summary>Trims the form's values and checks them. Null when the profile can be saved.</summary>
    public static string? Validate(AgentProfileDoc profile)
    {
        profile.Name = profile.Name.Trim();
        profile.Pwd = profile.Pwd.Trim();
        profile.Repo = profile.Repo.Trim();
        profile.Model = NullIfBlank(profile.Model);
        profile.Provider = NullIfBlank(profile.Provider);
        profile.Effort = NullIfBlank(profile.Effort);
        profile.Host = NullIfBlank(profile.Host);
        profile.RepoFolder = NullIfBlank(profile.RepoFolder);
        profile.HerdrSpace = NullIfBlank(profile.HerdrSpace);
        profile.Agent = NullIfBlank(profile.Agent) ?? "fx";
        profile.PermissionMode = string.IsNullOrWhiteSpace(profile.PermissionMode) ? "full-access" : profile.PermissionMode.Trim();
        if (profile.Name.Length == 0 || profile.Name.Length > 60) return "A name of 1 to 60 letters is needed.";
        if (profile.Agent is not ("fx" or "opencode")) return "The agent must be fx or opencode.";
        if (profile.Agent == "opencode" && profile.Model is not null && !profile.Model.Contains('/'))
            return "An opencode model must look like provider/model, for example opencode/deepseek-v4.1-flash-free.";
        if (profile.Host is not null && (profile.Host.Length > 253 || profile.Host.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '@'))))
            return "The host must look like an SSH destination: an alias, a host name, or user@host.";
        if (profile.HerdrSpace is not null && profile.Host is not null) return "A Herdr tab opens on the agent's machine, so it cannot be combined with a host.";
        if (profile.HerdrSpace is not null && profile.Agent == "opencode") return "A Herdr tab runs fx, so an opencode profile cannot use a Herdr space.";
        if (profile.Host is not null)
        {
            // v1 hosts are POSIX (macOS, Linux, or WSL behind an ssh alias): folders are absolute POSIX paths there.
            if (profile.RepoFolder is null || !IsPosixAbsolute(profile.Pwd) || !IsPosixAbsolute(profile.RepoFolder))
                return "On a remote host, the working folder and the repo folder must be full paths on that host, for example /home/you/worktrees.";
        }
        else
        {
            if (!Path.IsPathFullyQualified(profile.Pwd)) return "The working folder must be a full path on the agent's machine.";
            if (profile.RepoFolder is not null && !Path.IsPathFullyQualified(profile.RepoFolder))
                return "The repo folder must be a full path on the agent's machine.";
        }
        if (!profile.Repo.Contains('/')) return "The repo must look like owner/name.";
        if (profile.PermissionMode is not ("ask" or "auto" or "full-access")) return "Permission mode must be ask, auto or full-access.";
        if (profile.MaxLiveSessions is < 1 or > 10) return "Live sessions must be between 1 and 10.";
        return null;

        static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        static bool IsPosixAbsolute(string path) => path.StartsWith('/') && !path.Contains('\\');
    }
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
    /// <summary>When the issue was marked top priority. Null when unknown, or when it is not free to start.</summary>
    public DateTimeOffset? PrioritySince { get; set; }
}

/// <summary>The totals of all repos at one moment, recorded by the agent.</summary>
public sealed class HistoryPoint
{
    public DateTimeOffset At { get; set; }
    public int Open { get; set; }
    /// <summary>PRs merged in the 24 hours before <see cref="At"/>.</summary>
    public int Merged24h { get; set; }
    /// <summary>All open sessions. Null for a backfilled point.</summary>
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

/// <summary>A GitHub event worth waking the agent for. The agent reads these from the change feed. Expires after 7 days.</summary>
public sealed class EventDoc
{
    /// <summary>The GitHub delivery id, so a redelivery overwrites instead of duplicating.</summary>
    public string Id { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Action { get; set; }
    public int? Number { get; set; }
    /// <summary>True for a pull_request "closed" event whose PR was merged (not closed unmerged). The agent sweeps the repo's PRs for conflicts on that wake.</summary>
    public bool Merged { get; set; }
    public DateTimeOffset At { get; set; }
    public int Ttl { get; set; } = 7 * 24 * 60 * 60;
}

public sealed class OrcDb(Container config, Container commands, Container state, Container events)
{
    /// <summary>Uses the app's own identity (managed identity in Azure, your az login locally). No keys.</summary>
    public static OrcDb Create(string endpoint)
    {
        var client = new CosmosClient(endpoint, new DefaultAzureCredential(), new CosmosClientOptions
        {
            UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
        });
        var db = client.GetDatabase("orc");
        return new OrcDb(db.GetContainer("config"), db.GetContainer("commands"), db.GetContainer("state"), db.GetContainer("events"));
    }

    public async Task<StateDoc?> ReadStateAsync() => await ReadOrNull<StateDoc>(state, "current");

    public async Task<ConfigDoc?> ReadConfigAsync() => await ReadOrNull<ConfigDoc>(config, "config");

    public Task<List<CommandDoc>> RecentCommandsAsync(int take = 10) =>
        QueryCommandsAsync(new QueryDefinition($"SELECT TOP {take} * FROM c ORDER BY c.createdAt DESC"));

    /// <summary>Commands whose effect the state cannot show yet: not processed, or newer than the agent's last pass.</summary>
    public Task<List<CommandDoc>> PendingCommandsAsync(DateTimeOffset lastPass) =>
        QueryCommandsAsync(new QueryDefinition("SELECT * FROM c WHERE c.processed = false OR c.createdAt > @lastPass")
            .WithParameter("@lastPass", lastPass));

    /// <summary>The history documents of the days from <paramref name="since"/> on. "history-backfill" sorts after the dates, so it comes too.</summary>
    public Task<List<HistoryDoc>> HistoryAsync(DateTimeOffset since) =>
        QueryAsync<HistoryDoc>(state, new QueryDefinition("SELECT * FROM c WHERE STARTSWITH(c.id, 'history-') AND c.id >= @from")
            .WithParameter("@from", $"history-{since.UtcDateTime:yyyy-MM-dd}"));

    private Task<List<CommandDoc>> QueryCommandsAsync(QueryDefinition definition) => QueryAsync<CommandDoc>(commands, definition);

    private static async Task<List<T>> QueryAsync<T>(Container container, QueryDefinition definition)
    {
        var result = new List<T>();
        var query = container.GetItemQueryIterator<T>(definition);
        while (query.HasMoreResults) result.AddRange(await query.ReadNextAsync());
        return result;
    }

    public Task PutEventAsync(EventDoc doc, CancellationToken ct = default) => events.UpsertItemAsync(doc, new PartitionKey(doc.Repo), cancellationToken: ct);

    public Task QueueAsync(CommandDoc cmd) => commands.UpsertItemAsync(cmd, new PartitionKey(cmd.Id));

    /// <summary>The local agent profiles of the Agents tab ("agent-…" documents in the config container).</summary>
    public Task<List<AgentProfileDoc>> AgentProfilesAsync() =>
        QueryAsync<AgentProfileDoc>(config, new QueryDefinition("SELECT * FROM c WHERE STARTSWITH(c.id, 'agent-') ORDER BY c.name"));

    public Task PutAgentProfileAsync(AgentProfileDoc profile) =>
        config.UpsertItemAsync(profile, new PartitionKey(profile.Id));

    public async Task DeleteAgentProfileAsync(string id)
    {
        try { await config.DeleteItemAsync<AgentProfileDoc>(id, new PartitionKey(id)); }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
    }

    private static async Task<T?> ReadOrNull<T>(Container container, string id) where T : class
    {
        try
        {
            return (await container.ReadItemAsync<T>(id, new PartitionKey(id))).Resource;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
