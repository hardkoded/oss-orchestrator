using System.Text;
using System.Text.Json;

namespace OssOrchestrator.Agent;

public enum StuckAction { None, Nudge, Move }

/// <summary>
/// The local agents the orchestrator runs itself: up to the profile's live-session limit of fx or opencode ACP
/// sessions per enabled profile, each claiming the next free issue of its repo and working in its own worktree.
/// Sessions are started and resumed by the passes, can be sent messages while they run, and their worktrees are
/// removed when the session ends for good.
/// </summary>
public sealed class ManagedAgents(OrcContext orc, string? mcpUrl, TextWriter log)
{
    private readonly Dictionary<string, AcpClient> _live = [];
    private readonly Dictionary<string, StringBuilder> _transcripts = [];
    /// <summary>The profile each live session was started with, so edits can be applied to it instead of restarting it.</summary>
    private readonly Dictionary<string, AgentProfileDoc> _applied = [];
    /// <summary>The agent the live process actually speaks ("fx" or "opencode"), even after the profile is edited to the other one.</summary>
    private readonly Dictionary<string, string> _runningAgents = [];
    /// <summary>Agent changes already reported per session and wanted agent, so the notice is not repeated every pass.</summary>
    private readonly HashSet<string> _agentChangeNotices = [];
    /// <summary>When arriving messages last woke a pass, so the dashboard transcript stays fresh without a pass per chunk.</summary>
    private DateTimeOffset _lastMessageWake = DateTimeOffset.MinValue;
    /// <summary>When each live session last produced output or was sent something. Silent ones are nudged (see CheckStuckAsync).</summary>
    private readonly Dictionary<string, DateTimeOffset> _lastActivity = [];
    /// <summary>How often each session was nudged since its last output. Only output of the agent resets it.</summary>
    private readonly Dictionary<string, int> _idleNudges = [];
    /// <summary>"session》call id" → the type, name and command of a tool call, so its completion update can reuse them.</summary>
    private readonly Dictionary<string, (string Type, string Name, string? Command)> _toolSummaries = [];
    /// <summary>The kind of the last transcript entry per session, so streamed assistant text is stamped only at its start.</summary>
    private readonly Dictionary<string, string> _lastEntryKind = [];
    private readonly object _gate = new();

    /// <summary>Where the fx executable is. ORC_FX_PATH overrides the fx on the PATH.</summary>
    private static string FxPath => Environment.GetEnvironmentVariable("ORC_FX_PATH") ?? "fx";

    /// <summary>Where the opencode executable is. ORC_OPENCODE_PATH overrides the opencode on the PATH.</summary>
    private static string OpenCodePath => Environment.GetEnvironmentVariable("ORC_OPENCODE_PATH") ?? "opencode";

    /// <summary>The executable that runs the profile's ACP sessions here.</summary>
    private static string LocalProgram(AgentProfileDoc profile) => AgentBackend.IsOpenCode(profile) ? OpenCodePath : FxPath;

    /// <summary>The agent command on a remote host, where it is found on PATH rather than at a local override.</summary>
    private static string RemoteProgram(AgentProfileDoc profile) => AgentBackend.Name(profile);

    private const int TranscriptCap = 12000;

    /// <summary>Sent after a resume: the interrupted turn is not continued by the agent on its own.</summary>
    private static string ResumePrompt(string key) =>
        $"The orchestrator restarted and your previous turn was interrupted. Continue working on this issue ({key}). " +
        "If you were waiting for my reply to a question, do not proceed without it: restate the question if needed and wait. " +
        $"When you call get_messages, pass repo and issue of {key}.";

    /// <summary>Sent by the watchdog to a live session that has gone silent with nothing to wait for.</summary>
    private static string IdlePrompt(string key) =>
        "You seem stuck — no output for a while. If a command hangs, stop it. If you were in the middle of work, continue. " +
        "If you are waiting for my reply to a question, restate it if needed and wait. If you wait on other issues, keep checking them with get_messages. " +
        $"If your PR is ready and you wait for it to merge or close, keep polling get_messages. Pass repo and issue of {key} to it.";

    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(15);
    private const int MaxNudges = 3;

    /// <summary>
    /// What to do with a live session: nudge it after a silent stretch, also in the middle of a turn, and move it to
    /// the cloud when it stays silent after the last nudge. A session with something to wait for is never stuck.
    /// </summary>
    public static StuckAction CheckStuck(bool waits, TimeSpan silent, int nudges) =>
        waits || silent < StuckAfter ? StuckAction.None
        : nudges < MaxNudges ? StuckAction.Nudge
        : StuckAction.Move;

    /// <summary>Whether a session is quiet for a reason: it asked, it waits on another issue, or its PR is building or
    /// ready. A draft PR with green checks is not ready, so its session still has work to do.</summary>
    public static bool HasSomethingToWaitFor(string status, PrInfo? pr) =>
        status is "blocked" or "waiting"
        || pr is { Status: "building" } or { ChecksRunning: true } or { Status: "ready", IsDraft: false };

    /// <summary>The session updates that show the agent works. Our own prompts and the end of a turn are not among them,
    /// so an agent that only fails its turns is still found stuck.</summary>
    public static bool IsAgentOutput(string? updateKind) =>
        updateKind is "agent_message_chunk" or "agent_thought_chunk" or "tool_call" or "tool_call_update";

    private void ResetActivity(string key)
    {
        lock (_gate)
        {
            _lastActivity[key] = DateTimeOffset.UtcNow;
            _idleNudges.Remove(key);
        }
    }

    /// <summary>
    /// Nudges the live sessions that went silent and returns those that stayed silent after the last nudge.
    /// <paramref name="waits"/> holds the sessions the pass could read, by key: true when the session waits for
    /// something (an answer, another issue, its PR). A session that is not in it is left alone.
    /// </summary>
    public async Task<IReadOnlyList<string>> CheckStuckAsync(IReadOnlyDictionary<string, bool> waits)
    {
        List<string> keys;
        lock (_gate) keys = _live.Keys.Where(waits.ContainsKey).ToList();
        var stuck = new List<string>();
        if (keys.Count == 0) return stuck;
        var questions = new Dictionary<string, string?>();
        await orc.Local.WaitAsync();
        try
        {
            var local = await orc.Store.LoadLocalAsync();
            foreach (var key in keys) questions[key] = local.Sessions.GetValueOrDefault(key)?.Question;
        }
        finally { orc.Local.Release(); }

        var now = DateTimeOffset.UtcNow;
        foreach (var key in keys)
        {
            var waiting = waits[key] || questions[key] is not null;
            // A wait is not silence: the clock starts when it ends.
            if (waiting) { ResetActivity(key); continue; }
            AcpClient? client;
            DateTimeOffset last;
            int nudges;
            lock (_gate)
            {
                if (!_live.TryGetValue(key, out client)) continue;
                last = _lastActivity.GetValueOrDefault(key, now);
                nudges = _idleNudges.GetValueOrDefault(key);
            }
            var action = CheckStuck(waiting, now - last, nudges);
            if (action == StuckAction.None) continue;
            // Either way the next step is a full silent stretch away, also when the move fails.
            lock (_gate) { _lastActivity[key] = now; if (action == StuckAction.Nudge) _idleNudges[key] = nudges + 1; }
            if (action == StuckAction.Move) { stuck.Add(key); continue; }
            // Without steering a prompt waits for the turn to end, where it would be out of date. It still counts.
            if (!client.Busy || client.SupportsSteering) client.Send(IdlePrompt(key));
            await log.WriteLineAsync($"{DateTime.Now:T} {key} has been silent with nothing to wait for; nudge {nudges + 1} of {MaxNudges}");
            orc.Changed();
        }
        return stuck;
    }

    public bool IsLive(string key)
    {
        lock (_gate) return _live.ContainsKey(key);
    }

    /// <summary>True for a live session with no turn running and no prompt waiting.</summary>
    public bool IsIdle(string key)
    {
        lock (_gate) return _live.TryGetValue(key, out var client) && client.Idle;
    }

    /// <summary>The remembered tail of a session's messages and tool activity, or null when nothing was kept.</summary>
    public string? Transcript(string key)
    {
        lock (_gate) return _transcripts.TryGetValue(key, out var text) && text.Length > 0 ? text.ToString() : null;
    }

    /// <summary>
    /// Claims the next free issue for the profile, creates its worktree and starts its agent session with the worker
    /// prompt. Does nothing (and returns false) when the profile already runs its live-session limit of sessions,
    /// no issue is free, or the launch fails; a failed launch claims nothing: the session record, the in-progress
    /// label and the worktree are rolled back. True only when a session actually started, so the caller can fill
    /// the profile's remaining slots one launch at a time and stop at the first failure.
    /// </summary>
    public async Task<bool> LaunchAsync(AgentProfileDoc profile, RepoDoc settings, CancellationToken ct)
    {
        await orc.Claims.WaitAsync(ct);
        try
        {
            var target = HostTarget.FromProfile(profile, settings.Folder);
            List<int> usedPorts = [];
            await orc.Local.WaitAsync(ct);
            try
            {
                var local = await orc.Store.LoadLocalAsync();
                // The saved sessions are the count that matters, re-read here under the claim lock: a slot freed
                // or taken since the caller looked is seen, and the limit is never passed.
                if (local.Sessions.Values.Count(s => s.Managed && s.ProfileId == profile.Id) >= profile.LiveLimit) return false;
                if (target.IsRemote)
                    usedPorts = local.Sessions.Values
                        .Where(s => s.Managed && s.Host == target.Host && s.McpPort is int)
                        .Select(s => s.McpPort!.Value).ToList();
            }
            finally { orc.Local.Release(); }

            // A remote host that cannot run the session yet (asleep, agent not installed there) claims nothing:
            // the next pass tries again, so bringing the host up is all it takes.
            if (target.IsRemote)
            {
                var (preOk, preError) = await target.PreflightAsync(profile.Pwd, RemoteProgram(profile), ct);
                if (!preOk)
                {
                    await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: {preError}; not claiming an issue");
                    return false;
                }
            }
            var remotePort = target.IsRemote ? NextFreePort(usedPorts) : (int?)null;

            var claimed = await orc.ClaimAsync(settings, null, n => NewSession(profile, settings, target, n, remotePort), ct);
            if (claimed is not int n)
            {
                await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: no free issue in {settings.Repo}");
                return false;
            }
            var path = GitWorktree.PathOnHost(target, profile.Pwd, settings.Repo, n);
            var (ok, error) = await StartSessionAsync(profile, settings, target, n, path, remotePort, handover: false, ct);
            if (ok) return true;
            await RollbackAsync(settings, n, LocalDoc.Key(settings.Repo, n));
            await log.WriteLineAsync($"{DateTime.Now:T} could not start managed local agent {profile.Name} on {settings.Repo}#{n}: {error}");
            return false;
        }
        finally { orc.Claims.Release(); }
    }

    /// <summary>The record of a session that runs in a Herdr tab. The worker reports through the MCP server.</summary>
    public static CloudDoc NewHerdrSession(AgentProfileDoc profile, string worktree) => new()
    {
        Id = $"herdr-{Guid.NewGuid():N}",
        Local = true,
        Herdr = true,
        ProfileId = profile.Id,
        Worktree = worktree,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// <see cref="TakeOverAsync"/> for a profile with a Herdr space: opens an fx tab on the issue with the worker prompt
    /// and the handover note. The caller holds <see cref="OrcContext.Claims"/>. A worktree made here is removed when the
    /// tab does not open; its branch and a reused worktree are kept, since they can hold the earlier session's work.
    /// </summary>
    private async Task<(CloudDoc? Session, string Error)> TakeOverInHerdrAsync(AgentProfileDoc profile, RepoDoc settings, HostTarget target, int issue, string key, PrInfo? pr, CancellationToken ct)
    {
        // An earlier session of another profile can have left the branch checked out in its own folder.
        var path = await GitWorktree.FindAsync(target, issue, ct) ?? GitWorktree.PathOnHost(target, profile.Pwd, settings.Repo, issue);
        var session = NewHerdrSession(profile, path);
        await orc.Local.WaitAsync(ct);
        try
        {
            var local = await orc.Store.LoadLocalAsync();
            local.Sessions[key] = session;
            await orc.Store.SaveLocalAsync(local);
        }
        finally { orc.Local.Release(); }
        var created = false;
        string error;
        try
        {
            if (!(await target.ExistsAsync(path, ct)).Exists)
            {
                var (added, addError) = await GitWorktree.AddAsync(target, profile.Pwd, settings.Repo, issue, ct);
                if (!added) throw new InvalidOperationException($"could not create the worktree: {(addError.Length == 0 ? "git gave no reason" : addError)}");
                created = true;
            }
            var task = $"{LocalWork.Prompt(settings, issue, path)}\n\n{CloudSessions.HandoverNote(issue, pr)}";
            var (opened, tabOrError, terminal) = await HerdrTabs.OpenAsync(profile, settings.Repo, issue, path, task, ct);
            if (!opened) throw new InvalidOperationException(tabOrError);
            session.HerdrTab = tabOrError.Length == 0 ? null : tabOrError;
            session.HerdrTerminal = terminal.Length == 0 ? null : terminal;
            error = "";
        }
        catch (Exception e) when (e is not OperationCanceledException) { error = e.Message; }
        if (error.Length > 0)
        {
            await orc.ForgetAsync(key);
            if (created) await GitWorktree.RemoveAsync(target, path, issue, deleteBranch: false, CancellationToken.None);
            return (null, error);
        }
        // The tab runs now: failing to note its id must not undo the move, or the issue would have a tab and no session.
        try
        {
            await orc.Local.WaitAsync(ct);
            try
            {
                var local = await orc.Store.LoadLocalAsync();
                if (local.Sessions.TryGetValue(key, out var saved))
                {
                    saved.HerdrTab = session.HerdrTab;
                    saved.HerdrTerminal = session.HerdrTerminal;
                    await orc.Store.SaveLocalAsync(local);
                    session = saved;
                }
            }
            finally { orc.Local.Release(); }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await log.WriteLineAsync($"{DateTime.Now:T} opened a Herdr tab for {key} but could not save its id: {e.Message}");
        }
        orc.Changed();
        await log.WriteLineAsync($"{DateTime.Now:T} opened a Herdr tab in {profile.HerdrSpace} for local agent {profile.Name} to take over {key} in {path}");
        return (session, "");
    }

    /// <summary>The sessions a Herdr-tab profile runs now.</summary>
    public static int HerdrCount(AgentProfileDoc profile, IEnumerable<CloudDoc> sessions) =>
        sessions.Count(s => s.Herdr && s.ProfileId == profile.Id);

    /// <summary>
    /// Like <see cref="LaunchAsync"/> for a profile with a Herdr space: claims the next free issue, creates its
    /// worktree and opens an fx tab in the space with the worker prompt. The session is a plain local one
    /// (not managed): the worker reports through the MCP server. A failed launch claims nothing.
    /// </summary>
    public async Task<bool> LaunchHerdrAsync(AgentProfileDoc profile, RepoDoc settings, CancellationToken ct)
    {
        await orc.Claims.WaitAsync(ct);
        try
        {
            await orc.Local.WaitAsync(ct);
            try
            {
                var local = await orc.Store.LoadLocalAsync();
                if (HerdrCount(profile, local.Sessions.Values) >= profile.LiveLimit) return false;
            }
            finally { orc.Local.Release(); }

            var target = HostTarget.FromProfile(profile, settings.Folder);
            var claimed = await orc.ClaimAsync(settings, null, n => NewHerdrSession(profile, GitWorktree.PathOnHost(target, profile.Pwd, settings.Repo, n)), ct);
            if (claimed is not int issue)
            {
                await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: no free issue in {settings.Repo}");
                return false;
            }
            var key = LocalDoc.Key(settings.Repo, issue);
            var path = GitWorktree.PathOnHost(target, profile.Pwd, settings.Repo, issue);
            var (added, addError) = await GitWorktree.AddAsync(target, profile.Pwd, settings.Repo, issue, ct);
            var tab = "";
            var terminal = "";
            var error = added ? "" : $"could not create the worktree: {(addError.Length == 0 ? "git gave no reason" : addError)}";
            if (added)
            {
                var (opened, tabOrError, openedTerminal) = await HerdrTabs.OpenAsync(profile, settings.Repo, issue, path, LocalWork.Prompt(settings, issue, path), ct);
                if (opened) { tab = tabOrError; terminal = openedTerminal; } else { error = tabOrError; await GitWorktree.RemoveAsync(target, path, issue, false, CancellationToken.None); }
            }
            if (error.Length > 0)
            {
                await RollbackAsync(settings, issue, key);
                await log.WriteLineAsync($"{DateTime.Now:T} could not open a Herdr tab for local agent {profile.Name} on {settings.Repo}#{issue}: {error}");
                return false;
            }
            // The tab runs now: failing to note its id must not undo the launch, or the next pass opens a second one.
            try
            {
                await orc.Local.WaitAsync(ct);
                try
                {
                    var local = await orc.Store.LoadLocalAsync();
                    if (local.Sessions.TryGetValue(key, out var saved))
                    {
                        saved.HerdrTab = tab.Length == 0 ? null : tab;
                        saved.HerdrTerminal = terminal.Length == 0 ? null : terminal;
                        await orc.Store.SaveLocalAsync(local);
                    }
                }
                finally { orc.Local.Release(); }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await log.WriteLineAsync($"{DateTime.Now:T} opened a Herdr tab for {key} but could not save its id: {e.Message}");
            }
            orc.Changed();
            await log.WriteLineAsync($"{DateTime.Now:T} opened a Herdr tab in {profile.HerdrSpace} for local agent {profile.Name} on {settings.Repo}#{issue} in {path}");
            return true;
        }
        finally { orc.Claims.Release(); }
    }

    /// <summary>True when the profile opens its sessions as tabs of a Herdr space, not as fx processes the agent runs.</summary>
    public static bool UsesHerdr(AgentProfileDoc profile) => !string.IsNullOrWhiteSpace(profile.HerdrSpace);

    /// <summary>A profile with a Herdr space counts its tabs, any other its managed sessions.</summary>
    public static bool HasFreeSlot(AgentProfileDoc profile, IEnumerable<CloudDoc> sessions) =>
        (UsesHerdr(profile) ? HerdrCount(profile, sessions) : sessions.Count(s => s.Managed && s.ProfileId == profile.Id)) < profile.LiveLimit;

    public async Task<bool> HasFreeSlotAsync(AgentProfileDoc profile, CancellationToken ct)
    {
        await orc.Local.WaitAsync(ct);
        try { return HasFreeSlot(profile, (await orc.Store.LoadLocalAsync()).Sessions.Values); }
        finally { orc.Local.Release(); }
    }

    /// <summary>The cloud sessions that wait for a free local slot, the longest waiting first.</summary>
    public static List<(RepoDoc Repo, int Issue)> QueuedForLocal(ConfigDoc config) =>
        config.Repos
            .SelectMany(r => r.Cloud.Where(kv => kv.Value is { Local: false, LocalQueuedAt: not null }),
                (r, kv) => (Repo: r, Issue: int.Parse(kv.Key), At: kv.Value.LocalQueuedAt))
            .OrderBy(q => q.At)
            .Select(q => (q.Repo, q.Issue))
            .ToList();

    /// <summary>Why the profile cannot take over a session now, or null when it can: it runs its live-session limit,
    /// or its machine cannot run a session. Checked before the cloud session is told to stop.</summary>
    public async Task<string?> CannotTakeOverAsync(AgentProfileDoc profile, RepoDoc settings, CancellationToken ct)
    {
        await orc.Local.WaitAsync(ct);
        try
        {
            var local = await orc.Store.LoadLocalAsync();
            if (!HasFreeSlot(profile, local.Sessions.Values))
                return $"local agent {profile.Name} has no free slot";
        }
        finally { orc.Local.Release(); }
        if (UsesHerdr(profile))
        {
            if (AgentBackend.IsOpenCode(profile)) return $"local agent {profile.Name} has a Herdr space, which runs fx, not opencode";
            if (!string.IsNullOrWhiteSpace(profile.Host)) return $"local agent {profile.Name} has a Herdr space, which cannot be combined with a host";
        }
        var target = HostTarget.FromProfile(profile, settings.Folder);
        if (!target.IsRemote)
        {
            foreach (var folder in new[] { profile.Pwd, settings.Folder })
                if (!Directory.Exists(RepoPaths.Normalize(folder))) return $"the folder {folder} does not exist";
            var name = AgentBackend.Name(profile);
            try { return (await target.RunAsync(null, LocalProgram(profile), ["--version"], ct)).ExitCode == 0 ? null : $"{name} does not run"; }
            catch (Exception e) { return $"{name} does not run: {e.Message}"; }
        }
        var (ok, error) = await target.PreflightAsync(profile.Pwd, RemoteProgram(profile), ct);
        return ok ? null : error;
    }

    /// <summary>
    /// Starts an fx session of the profile on an issue another session worked on: a managed one, or a tab for a profile
    /// with a Herdr space. It reuses the issue's worktree when one is left. Returns the session record, or the reason
    /// it did not start, in which case nothing is kept.
    /// </summary>
    public async Task<(CloudDoc? Session, string Error)> TakeOverAsync(AgentProfileDoc profile, RepoDoc settings, int issue, CancellationToken ct, PrInfo? pr = null)
    {
        await orc.Claims.WaitAsync(ct);
        try
        {
            if (await CannotTakeOverAsync(profile, settings, ct) is { } reason) return (null, reason);
            var target = HostTarget.FromProfile(profile, settings.Folder);
            var key = LocalDoc.Key(settings.Repo, issue);
            // A managed session of a profile with a Herdr space is ended by the next pass, so such a profile takes over in a tab.
            if (UsesHerdr(profile)) return await TakeOverInHerdrAsync(profile, settings, target, issue, key, pr, ct);
            var remotePort = target.IsRemote ? await AllocateRemotePortAsync(target, key) : null;
            var session = NewSession(profile, settings, target, issue, remotePort);
            // An earlier session of another profile can have left the branch checked out in its own folder.
            var path = await GitWorktree.FindAsync(target, issue, ct) ?? session.Worktree!;
            session.Worktree = path;
            await orc.Local.WaitAsync(ct);
            try
            {
                var local = await orc.Store.LoadLocalAsync();
                local.Sessions[key] = session;
                await orc.Store.SaveLocalAsync(local);
            }
            finally { orc.Local.Release(); }
            var (ok, error) = await StartSessionAsync(profile, settings, target, issue, path, remotePort, handover: true, ct, pr);
            if (!ok)
            {
                await orc.ForgetAsync(key);
                return (null, error);
            }
            // Read back, so the record the caller keeps has the fx session id.
            await orc.Local.WaitAsync(ct);
            try { return ((await orc.Store.LoadLocalAsync()).Sessions.GetValueOrDefault(key) ?? session, ""); }
            finally { orc.Local.Release(); }
        }
        finally { orc.Claims.Release(); }
    }

    private static CloudDoc NewSession(AgentProfileDoc profile, RepoDoc settings, HostTarget target, int issue, int? remotePort) => new()
    {
        Id = $"managed-{Guid.NewGuid():N}",
        Local = true,
        Managed = true,
        ProfileId = profile.Id,
        Worktree = GitWorktree.PathOnHost(target, profile.Pwd, settings.Repo, issue),
        Host = target.IsRemote ? target.Host : null,
        RepoFolder = target.IsRemote ? target.RepoFolder : null,
        McpPort = remotePort,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// Creates the worktree and starts the fx session with the worker prompt, for a session already saved. On failure
    /// the fx process is stopped and a worktree made here is removed. A reused one is never removed: it can hold
    /// unpushed work.
    /// </summary>
    private async Task<(bool Ok, string Error)> StartSessionAsync(AgentProfileDoc profile, RepoDoc settings, HostTarget target, int n, string path, int? remotePort, bool handover, CancellationToken ct, PrInfo? pr = null)
    {
        var key = LocalDoc.Key(settings.Repo, n);
        AcpClient? client = null;
        var created = false;
        try
        {
            if (!handover || !(await target.ExistsAsync(path, ct)).Exists)
            {
                var (added, error) = await GitWorktree.AddAsync(target, profile.Pwd, settings.Repo, n, ct);
                if (!added) return (false, $"could not create the worktree: {error}");
                created = true;
            }
            Discard(key);   // a relaunch on this issue starts its transcript from nothing
            var (started, sessionMcpUrl) = StartClient(profile, key, path, target, remotePort);
            client = started;
            await client.InitializeAsync(ct);
            var sessionId = await client.NewSessionAsync(path, sessionMcpUrl, ct);
            await ConfigureAsync(client, profile, ct);
            lock (_gate)
            {
                _live[key] = client;
                _applied[key] = Clone(profile);
                _runningAgents[key] = AgentBackend.Name(profile);
            }
            await SaveAcpSessionIdAsync(key, sessionId);
            var prompt = LocalWork.Prompt(settings, n, path, target.IsRemote ? target.RepoFolder : settings.Folder);
            client.Send(handover ? $"{prompt}\n\n{CloudSessions.HandoverNote(n, pr)}" : prompt);
            ResetActivity(key);
            orc.Changed();
            await log.WriteLineAsync($"{DateTime.Now:T} started managed local agent {profile.Name} on {settings.Repo}#{n} in {target.Describe(path)} (acp session {sessionId})");
            return (true, "");
        }
        catch (Exception e)
        {
            if (client is not null) { lock (_gate) { _live.Remove(key); _runningAgents.Remove(key); } await client.DisposeAsync(); }
            Discard(key);
            if (created) await GitWorktree.RemoveAsync(target, path, n, deleteBranch: !handover, ct);
            return (false, e.Message);
        }
    }

    /// <summary>
    /// Applies the profile's agent settings after a session is created or resumed. fx takes model, provider, effort
    /// and permission mode on its command line; opencode takes them as session config options (provider is part of
    /// its model id). opencode's model is always set, so a blank model uses its default free DeepSeek model instead
    /// of whatever the machine happens to have selected.
    /// </summary>
    private static async Task ConfigureAsync(AcpClient client, AgentProfileDoc profile, CancellationToken ct)
    {
        if (!AgentBackend.IsOpenCode(profile)) return;
        await client.SetConfigOptionAsync("model", AgentBackend.OpenCodeModel(profile), ct);
        if (!string.IsNullOrWhiteSpace(profile.Effort))
            await client.SetConfigOptionAsync("effort", profile.Effort.Trim(), ct);
    }

    /// <summary>
    /// Reconnects to the ACP session of a managed local session that has no live connection (after an agent
    /// restart). When it cannot be resumed, the session is forgotten but its worktree is kept for the user.
    /// </summary>
    public async Task ResumeAsync(AgentProfileDoc profile, RepoDoc settings, string key, CloudDoc doc, CancellationToken ct)
    {
        if (IsLive(key)) return;
        var target = HostTarget.FromDoc(doc, settings.Folder);
        var worktree = string.IsNullOrEmpty(doc.Worktree) ? null : target.IsRemote ? doc.Worktree : RepoPaths.Normalize(doc.Worktree);
        if (string.IsNullOrEmpty(doc.AcpSessionId) || string.IsNullOrEmpty(worktree))
        {
            Discard(key);
            await orc.ForgetAsync(key);
            await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: {key} has no resumable ACP session, forgot it (worktree kept{(worktree is null ? "" : $" at {target.Describe(worktree)}")})");
            return;
        }
        // A remote host that cannot be reached (asleep, distro down) keeps its session: the next pass retries.
        // A reachable host whose worktree is gone forgets the session, as a local one always did.
        var (exists, reachable) = target.IsRemote
            ? await target.ExistsAsync(worktree!, ct)
            : (Directory.Exists(worktree!), true);
        if (!reachable)
        {
            Discard(key);
            await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: could not reach {target.Host} for {key}; keeping the session, will retry (worktree at {target.Describe(worktree!)})");
            return;
        }
        if (!exists)
        {
            Discard(key);
            await orc.ForgetAsync(key);
            await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: {key} has no resumable ACP session, forgot it (worktree kept at {target.Describe(worktree!)})");
            return;
        }
        var remotePort = doc.McpPort;
        if (target.IsRemote && remotePort is null)
        {
            remotePort = await AllocateRemotePortAsync(target, key);
            if (remotePort is int p) await SaveMcpPortAsync(key, p);
        }
        AcpClient? client = null;
        try
        {
            var (started, sessionMcpUrl) = StartClient(profile, key, worktree!, target, remotePort);
            client = started;
            await client.InitializeAsync(ct);
            await client.ResumeSessionAsync(doc.AcpSessionId, worktree!, ct, sessionMcpUrl);
            await ConfigureAsync(client, profile, ct);
            lock (_gate)
            {
                _live[key] = client;
                _applied[key] = Clone(profile);
                _runningAgents[key] = AgentBackend.Name(profile);
                // The transcript before the restart is still in the session record: keep showing it, minus the
                // old call-id-only tool lines that no longer render usefully.
                var buffer = new StringBuilder();
                if (!string.IsNullOrEmpty(doc.Transcript)) buffer.Append(StripLegacyToolLines(doc.Transcript));
                _transcripts[key] = buffer;
            }
            // The turn that was running when the old process died does not restart by itself, so say what happened.
            client.Send(doc.CleanupSentAt is null ? ResumePrompt(key) : MergeCleanup.Prompt(key));
            ResetActivity(key);
            orc.Changed();
            await log.WriteLineAsync($"{DateTime.Now:T} resumed managed local agent {profile.Name} on {key}");
        }
        catch (Exception e)
        {
            if (client is not null) await client.DisposeAsync();
            Discard(key);
            // The host went away mid-resume (transport died) rather than the agent refusing: keep the session and
            // retry next pass. The agent answering with an error means the saved session is really gone: forget it.
            if (target.IsRemote && e is IOException or TimeoutException)
            {
                await log.WriteLineAsync($"{DateTime.Now:T} could not resume managed local agent {profile.Name} on {key}: {e.Message}. Keeping the session, will retry (worktree at {target.Describe(worktree!)})");
                return;
            }
            await orc.ForgetAsync(key);
            await log.WriteLineAsync($"{DateTime.Now:T} could not resume managed local agent {profile.Name} on {key}: {e.Message}. Forgot the session, kept its worktree at {target.Describe(worktree!)}");
        }
    }

    /// <summary>Sends a message to a running managed session. Null when it has no live connection.</summary>
    public bool? SendAsync(string key, string text)
    {
        AcpClient? client;
        lock (_gate) _live.TryGetValue(key, out client);
        if (client is null || client.SessionId is null) return null;
        client.Send(text);
        // A full silent stretch to answer, but a message from here is no output, so the nudge count stays.
        lock (_gate) _lastActivity[key] = DateTimeOffset.UtcNow;
        return true;
    }

    /// <summary>Drops a session's remembered transcript and applied profile. Nothing is kept once a session is over.</summary>
    public void Discard(string key)
    {
        lock (_gate)
        {
            _transcripts.Remove(key);
            _applied.Remove(key);
            _runningAgents.Remove(key);
            _agentChangeNotices.RemoveWhere(k => k.StartsWith($"{key}»", StringComparison.Ordinal));
            _lastActivity.Remove(key);
            _idleNudges.Remove(key);
            foreach (var id in _toolSummaries.Keys.Where(k => k.StartsWith($"{key}»", StringComparison.Ordinal)).ToList())
                _toolSummaries.Remove(id);
            _lastEntryKind.Remove(key);
        }
    }

    private static AgentProfileDoc Clone(AgentProfileDoc p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Pwd = p.Pwd,
        Repo = p.Repo,
        Agent = p.Agent,
        Model = p.Model,
        Provider = p.Provider,
        Effort = p.Effort,
        PermissionMode = p.PermissionMode,
        Enabled = p.Enabled,
        Host = p.Host,
        RepoFolder = p.RepoFolder,
        MaxLiveSessions = p.MaxLiveSessions,
    };

    private static string ModeOf(string? mode) => mode is "ask" or "auto" or "full-access" ? mode : "full-access";

    /// <summary>
    /// Applies a profile edit to its running session: model, provider, effort and permission mode change on the
    /// live ACP session (between turns), so editing a profile needs no restart. Working folder, repo, host and
    /// the agent itself belong to the session's process or worktree, so they apply to its next session instead.
    /// A change that lands mid-turn is retried on the next pass.
    /// </summary>
    public async Task ApplyChangesAsync(AgentProfileDoc profile, string key)
    {
        AcpClient? client;
        AgentProfileDoc? applied;
        string? runningAgent;
        lock (_gate)
        {
            _live.TryGetValue(key, out client);
            _applied.TryGetValue(key, out applied);
            _runningAgents.TryGetValue(key, out runningAgent);
        }
        if (client is null || client.SessionId is null || applied is null) return;
        var appliedChanges = new List<string>();
        var busy = false;

        async Task TryAsync(string what, Func<Task> change)
        {
            try { await change(); appliedChanges.Add(what); }
            catch (AcpException e) when (e.Code == -32600) { busy = true; }
            catch (Exception e)
            {
                await log.WriteLineAsync($"{DateTime.Now:T} could not apply {what} to {key}: {e.Message}");
            }
        }

        var runningOpenCode = (runningAgent ?? AgentBackend.Name(applied)) == "opencode";
        var profileOpenCode = AgentBackend.IsOpenCode(profile);
        if (runningOpenCode != profileOpenCode)
        {
            var notice = $"{key}»{AgentBackend.Name(profile)}";
            bool first;
            lock (_gate) first = _agentChangeNotices.Add(notice);
            if (first)
                await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: its agent changed; that applies to its next session, not {key}");
            return;
        }

        if (runningOpenCode)
        {
            // opencode carries the provider in its model id and has no permission mode here (those apply to fx).
            var wantModel = AgentBackend.OpenCodeModel(profile);
            var oldModel = AgentBackend.OpenCodeModel(applied);
            var wantEffort = string.IsNullOrWhiteSpace(profile.Effort) ? null : profile.Effort.Trim();
            var oldEffort = string.IsNullOrWhiteSpace(applied.Effort) ? null : applied.Effort.Trim();
            var modelChanged = wantModel != oldModel;
            if (modelChanged)
                await TryAsync($"model {wantModel}", () => client.SetConfigOptionAsync("model", wantModel, CancellationToken.None));
            if (wantEffort is not null && (wantEffort != oldEffort || modelChanged))
                await TryAsync($"effort {wantEffort}", () => client.SetConfigOptionAsync("effort", wantEffort, CancellationToken.None));
            else if (wantEffort is null && oldEffort is not null)
                await TryAsync("effort default", () => client.SetConfigOptionAsync("effort", "default", CancellationToken.None));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(profile.Model) && profile.Model != applied.Model)
                await TryAsync($"model {profile.Model}", () => client.SetConfigOptionAsync("model", profile.Model!, CancellationToken.None));
            if (!string.IsNullOrWhiteSpace(profile.Provider) && profile.Provider != applied.Provider)
                await TryAsync($"provider {profile.Provider}", () => client.SetConfigOptionAsync("provider", profile.Provider!, CancellationToken.None));
            if (!string.IsNullOrWhiteSpace(profile.Effort) && profile.Effort != applied.Effort)
                await TryAsync($"effort {profile.Effort}", () => client.SetConfigOptionAsync("effort", profile.Effort!, CancellationToken.None));
            if (ModeOf(profile.PermissionMode) != ModeOf(applied.PermissionMode))
                await TryAsync($"permission mode {ModeOf(profile.PermissionMode)}", () => client.SetModeAsync(ModeOf(profile.PermissionMode), CancellationToken.None));
        }
        if (profile.Pwd != applied.Pwd || profile.Repo != applied.Repo || profile.Host != applied.Host || profile.RepoFolder != applied.RepoFolder)
            await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: its working folder, repo or host changed; that applies to its next session, not {key}");

        // Mid-turn failures retry next pass; anything else is recorded so a rejected change is not retried forever.
        if (busy) return;
        lock (_gate) _applied[key] = Clone(profile);
        if (appliedChanges.Count > 0)
            await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: applied {string.Join(", ", appliedChanges)} to {key} without a restart");
    }

    /// <summary>
    /// Stops a managed session: cancels its turn, closes the fx session and discards its transcript. The worktree
    /// is the caller's to remove or keep.
    /// </summary>
    public async Task StopAsync(string key)
    {
        AcpClient? client;
        lock (_gate) { _live.TryGetValue(key, out client); _live.Remove(key); }
        if (client is not null)
        {
            client.Cancel();
            await client.CloseAsync();
        }
        Discard(key);
    }

    /// <summary>Keeps the shown transcripts current: copies each live session's tail into its record and into the pass's copy.</summary>
    public async Task FlushAsync(ConfigDoc config)
    {
        var changed = false;
        await orc.Local.WaitAsync();
        try
        {
            var local = await orc.Store.LoadLocalAsync();
            foreach (var (key, session) in local.Sessions.Where(kv => kv.Value.Managed))
            {
                if (Transcript(key) is not { } text || session.Transcript == text) continue;
                session.Transcript = text;
                changed = true;
                var hash = key.LastIndexOf('#');
                if (hash > 0 && int.TryParse(key[(hash + 1)..], out var n))
                    config.Repos.FirstOrDefault(r => r.Repo == key[..hash])?.Cloud.GetValueOrDefault(n.ToString())?.Transcript = text;
            }
            if (changed) await orc.Store.SaveLocalAsync(local);
        }
        finally { orc.Local.Release(); }
    }

    private async Task SaveAcpSessionIdAsync(string key, string sessionId)
    {
        await orc.Local.WaitAsync();
        try
        {
            var local = await orc.Store.LoadLocalAsync();
            if (local.Sessions.TryGetValue(key, out var session))
            {
                session.AcpSessionId = sessionId;
                await orc.Store.SaveLocalAsync(local);
            }
        }
        finally { orc.Local.Release(); }
    }

    private async Task RollbackAsync(RepoDoc settings, int issue, string key)
    {
        await orc.ForgetAsync(key);
        try { await IssueLabels.RemoveInProgressAsync(settings.Folder, issue, CancellationToken.None); }
        catch (Exception e) { await log.WriteLineAsync($"{DateTime.Now:T} could not clear in-progress on {settings.Repo}#{issue} after a failed managed launch: {e.Message}"); }
    }

    /// <summary>Starts the ACP process for a session, locally or over ssh on the profile's host, and returns it
    /// with the MCP url the session should use: this machine's own, or the forwarded port on the host.</summary>
    private (AcpClient Client, string? McpUrl) StartClient(AgentProfileDoc profile, string key, string worktree, HostTarget target, int? remotePort)
    {
        void OnError(string error) { _ = log.WriteLineAsync($"{DateTime.Now:T} managed {key}: {error}"); orc.Changed(); }
        void OnTurnEnd() => orc.Changed();
        var args = AgentBackend.Args(profile);
        var name = AgentBackend.Name(profile);
        if (!target.IsRemote)
            return (AcpClient.Start(LocalProgram(profile), args, worktree, update => AppendUpdate(key, update), OnError, OnTurnEnd, name), mcpUrl);
        var port = remotePort ?? NextFreePort([]);
        var sessionUrl = RemoteMcpUrl(mcpUrl, port);
        var forward = sessionUrl is null ? null : ForwardSpec(mcpUrl, port);
        return (AcpClient.StartSsh(HostTarget.SshPath, target.Host!, RemoteProgram(profile), args, worktree, forward,
            update => AppendUpdate(key, update), OnError, OnTurnEnd), sessionUrl);
    }

    /// <summary>The first loopback port from 15391 that no live session on the host already forwards to. Pure.</summary>
    public static int NextFreePort(IEnumerable<int> used)
    {
        var taken = used.ToHashSet();
        var port = 15391;
        while (taken.Contains(port)) port++;
        return port;
    }

    /// <summary>The MCP url as the remote fx must reach it: the same server, through this session's forward on
    /// the host's loopback. Null when this machine's MCP server did not start. Pure.</summary>
    public static string? RemoteMcpUrl(string? mcpUrl, int remotePort)
    {
        if (string.IsNullOrWhiteSpace(mcpUrl)) return null;
        var path = Uri.TryCreate(mcpUrl, UriKind.Absolute, out var uri) && uri.AbsolutePath.Length > 1 ? uri.AbsolutePath : "/mcp";
        return $"http://127.0.0.1:{remotePort}{path}";
    }

    /// <summary>The ssh -R spec carrying this machine's MCP port to the host's forwarded port. Pure.</summary>
    public static string ForwardSpec(string? mcpUrl, int remotePort) =>
        $"127.0.0.1:{remotePort}:127.0.0.1:{OrchMcpPort(mcpUrl)}";

    private static int OrchMcpPort(string? mcpUrl) =>
        Uri.TryCreate(mcpUrl, UriKind.Absolute, out var uri) && uri.Port > 0 ? uri.Port : 5391;

    /// <summary>A free forwarded port for a resumed session that never recorded one, from the stored sessions.</summary>
    private async Task<int?> AllocateRemotePortAsync(HostTarget target, string exceptKey)
    {
        await orc.Local.WaitAsync();
        try
        {
            var local = await orc.Store.LoadLocalAsync();
            return NextFreePort(local.Sessions
                .Where(kv => kv.Key != exceptKey && kv.Value.Managed && kv.Value.Host == target.Host && kv.Value.McpPort is int)
                .Select(kv => kv.Value.McpPort!.Value));
        }
        finally { orc.Local.Release(); }
    }

    private async Task SaveMcpPortAsync(string key, int port)
    {
        await orc.Local.WaitAsync();
        try
        {
            var local = await orc.Store.LoadLocalAsync();
            if (local.Sessions.TryGetValue(key, out var session))
            {
                session.McpPort = port;
                await orc.Store.SaveLocalAsync(local);
            }
        }
        finally { orc.Local.Release(); }
    }

    /// <summary>Drops transcript lines from before the type-name-command format: "· call_&lt;hex&gt; (completed|failed)?" lines.</summary>
    public static string StripLegacyToolLines(string transcript)
    {
        var kept = transcript.Split('\n').Where(line =>
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("· call_", StringComparison.Ordinal)) return true;
            var rest = trimmed["· call_".Length..];
            var token = rest.Split(' ')[0];
            var tail = rest[token.Length..].Trim();
            return !(token.Length >= 8 && token.All(char.IsAsciiHexDigit) && tail is "" or "completed" or "failed");
        });
        return string.Join('\n', kept);
    }

    private void AppendUpdate(string key, JsonElement parameters)
    {
        if (!parameters.TryGetProperty("update", out var update)) return;
        var kind = update.TryGetProperty("sessionUpdate", out var k) ? k.GetString() : null;
        var callId = update.TryGetProperty("toolCallId", out var c) ? c.GetString() : null;
        if (IsAgentOutput(kind)) ResetActivity(key);
        string? text;
        if (kind == "tool_call" && callId is not null)
        {
            var parts = ToolParts(update);
            lock (_gate) _toolSummaries[$"{key}»{callId}"] = parts;
            text = ToolLine(parts, null);
        }
        else if (kind == "tool_call_update" && callId is not null)
        {
            // opencode sends the command in an in_progress update and a completion update with no name or input:
            // remember everything each update adds so the completion line keeps the tool and its command.
            var id = $"{key}»{callId}";
            (string Type, string Name, string? Command) parts;
            lock (_gate)
            {
                parts = _toolSummaries.TryGetValue(id, out var known) ? MergeToolParts(known, update) : ToolParts(update);
                _toolSummaries[id] = parts;
            }
            var status = update.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            text = status is "failed" or "completed" ? ToolLine(parts, status) : null;
        }
        else text = DescribeUpdate(update);
        if (text is null) return;
        lock (_gate)
        {
            if (!_transcripts.TryGetValue(key, out var buffer)) buffer = _transcripts[key] = new StringBuilder();
            // Stamp each entry with the time it arrived; streamed assistant chunks only at their first fragment.
            if (!(kind == "agent_message_chunk" && _lastEntryKind.GetValueOrDefault(key) == kind))
                text = $"[{DateTimeOffset.Now:HH:mm:ss}] " + text.TrimStart('\n');
            _lastEntryKind[key] = kind ?? "";
            buffer.Append(text);
            if (buffer.Length > TranscriptCap) buffer.Remove(0, buffer.Length - TranscriptCap);
            // Wake a pass at most once a minute while messages arrive, so the dashboard shows them promptly;
            // the pass is what flushes transcripts into the state the dashboard reads.
            var now = DateTimeOffset.UtcNow;
            if (now - _lastMessageWake >= TimeSpan.FromMinutes(1))
            {
                _lastMessageWake = now;
                orc.Changed();
            }
        }
    }

    /// <summary>What one session update looks like in a transcript. Null for updates the dashboard does not show (thoughts, usage, notices).</summary>
    public static string? DescribeUpdate(JsonElement update)
    {
        var kind = update.TryGetProperty("sessionUpdate", out var k) ? k.GetString() : null;
        string? Text() => update.TryGetProperty("content", out var content) && content.TryGetProperty("text", out var t) ? t.GetString() : null;
        string? Field(string name) => update.TryGetProperty(name, out var f) ? f.GetString() : null;
        return kind switch
        {
            "agent_message_chunk" => Text(),
            "user_message_chunk" => Text() is { } text ? $"\n> {text}\n" : null,
            "tool_call" => ToolLine(ToolParts(update), null),
            "tool_call_update" when Field("status") is "failed" or "completed" => ToolLine(ToolParts(update), Field("status")),
            _ => null,
        };
    }

    /// <summary>The type, tool name and command of a tool update as the transcript shows them: "execute - shell: gh …". The call id and the transient title are left out.</summary>
    private static (string Type, string Name, string? Command) ToolParts(JsonElement update)
    {
        string? Field(string name) => update.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        var type = Field("kind") ?? Field("type") ?? "tool";
        var name = Field("name") ?? Field("tool_name") ?? Field("title") ?? "tool call";
        return (type, name, CommandOf(update));
    }

    /// <summary>A tool update fills in what the earlier call did not have (opencode's command arrives on in_progress), never blanks a known field.</summary>
    private static (string Type, string Name, string? Command) MergeToolParts((string Type, string Name, string? Command) known, JsonElement update)
    {
        string? Field(string name) => update.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        var type = Field("kind") ?? Field("type") ?? known.Type;
        var name = Field("name") ?? Field("tool_name") ?? known.Name;
        if (name == "tool call" && Field("title") is { Length: > 0 } title) name = title;
        return (type, name, CommandOf(update) ?? known.Command);
    }

    private static string ToolLine((string Type, string Name, string? Command) parts, string? status)
    {
        var line = parts.Command is null ? $"{parts.Type} - {parts.Name}" : $"{parts.Type} - {parts.Name}: {parts.Command}";
        return status is null ? $"· {line}\n" : $"· {line} ({status})\n";
    }

    /// <summary>The command an update carries: rawInput.command, a command inside an arguments_json string, or a command_result.</summary>
    private static string? CommandOf(JsonElement update)
    {
        string? From(JsonElement holder)
        {
            if (holder.ValueKind != JsonValueKind.Object) return null;
            if (holder.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String) return Shorten(c.GetString());
            if (holder.TryGetProperty("arguments_json", out var a) && a.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var doc = JsonDocument.Parse(a.GetString() ?? "");
                    return From(doc.RootElement);
                }
                catch (JsonException) { return null; }
            }
            return null;
        }

        if (update.TryGetProperty("rawInput", out var raw) && From(raw) is { } command) return command;
        if (From(update) is { } direct) return direct;
        if (update.TryGetProperty("command_result", out var result) && From(result) is { } ran) return ran;
        return null;
    }

    private static string? Shorten(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var oneLine = string.Join(' ', text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim();
        return oneLine.Length > 160 ? oneLine[..160] + "…" : oneLine;
    }
}
