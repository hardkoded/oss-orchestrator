using System.Text;
using System.Text.Json;

namespace OssOrchestrator.Agent;

/// <summary>
/// The local agents the orchestrator runs itself: up to the profile's live-session limit of fx ACP sessions per
/// enabled profile, each claiming the next free issue of its repo and working in its own worktree. Sessions are
/// started and resumed by the passes, can be sent messages while they run, and their worktrees are removed when
/// the session ends for good.
/// </summary>
public sealed class ManagedAgents(OrcContext orc, string? mcpUrl, TextWriter log)
{
    private readonly Dictionary<string, AcpClient> _live = [];
    private readonly Dictionary<string, StringBuilder> _transcripts = [];
    /// <summary>The profile each live session was started with, so edits can be applied to it instead of restarting it.</summary>
    private readonly Dictionary<string, AgentProfileDoc> _applied = [];
    /// <summary>When arriving messages last woke a pass, so the dashboard transcript stays fresh without a pass per chunk.</summary>
    private DateTimeOffset _lastMessageWake = DateTimeOffset.MinValue;
    /// <summary>When each live session last talked, was sent a prompt or ended a turn. Idle sessions are nudged (see NudgeIdleAsync).</summary>
    private readonly Dictionary<string, DateTimeOffset> _lastActivity = [];
    /// <summary>How often each session was nudged since it last talked. Reset by any activity.</summary>
    private readonly Dictionary<string, int> _idleNudges = [];
    /// <summary>"session》call id" → the type, name and command of a tool call, so its completion update can reuse them.</summary>
    private readonly Dictionary<string, (string Type, string Name, string? Command)> _toolSummaries = [];
    /// <summary>The kind of the last transcript entry per session, so streamed assistant text is stamped only at its start.</summary>
    private readonly Dictionary<string, string> _lastEntryKind = [];
    private readonly object _gate = new();

    /// <summary>Where the fx executable is. ORC_FX_PATH overrides the fx on the PATH.</summary>
    private static string FxPath => Environment.GetEnvironmentVariable("ORC_FX_PATH") ?? "fx";

    private const int TranscriptCap = 12000;

    /// <summary>Sent after a resume: the interrupted turn is not continued by fx on its own.</summary>
    private const string ResumePrompt =
        "The orchestrator restarted and your previous turn was interrupted. Continue working on this issue. " +
        "If you were waiting for my reply to a question, do not proceed without it: restate the question if needed and wait.";

    /// <summary>Sent by the watchdog to a live session that has gone quiet with no question pending.</summary>
    private const string IdlePrompt =
        "You seem idle — your last turn may have been interrupted. If you were in the middle of work, continue. " +
        "If you are waiting for my reply to a question, restate it if needed and wait. If you wait on other issues, keep checking them with get_messages. " +
        "If your PR is ready and you wait for it to merge or close, keep polling get_messages.";

    /// <summary>Whether a quiet live session should be nudged: not mid-turn, not waiting for an answer, quiet a while, not nudged to death.</summary>
    public static bool ShouldNudgeIdle(bool busy, string? question, TimeSpan idle, int nudges) =>
        !busy && question is null && idle >= TimeSpan.FromMinutes(5) && nudges < 3;

    private void TouchActivity(string key)
    {
        lock (_gate)
        {
            _lastActivity[key] = DateTimeOffset.UtcNow;
            _idleNudges.Remove(key);
        }
    }

    /// <summary>
    /// Nudges live sessions that went quiet without a question pending — an interrupted turn (a restart, an fx
    /// hiccup) must not leave a worker idle forever waiting for a human to notice. At most three nudges per
    /// quiet stretch; any activity resets the count.
    /// </summary>
    public async Task NudgeIdleAsync()
    {
        List<string> keys;
        lock (_gate) keys = _live.Keys.ToList();
        if (keys.Count == 0) return;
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
            AcpClient? client;
            DateTimeOffset last;
            int nudges;
            lock (_gate)
            {
                if (!_live.TryGetValue(key, out client)) continue;
                last = _lastActivity.GetValueOrDefault(key, now);
                nudges = _idleNudges.GetValueOrDefault(key);
            }
            if (!ShouldNudgeIdle(client.Busy, questions[key], now - last, nudges)) continue;
            lock (_gate) { _idleNudges[key] = nudges + 1; _lastActivity[key] = now; }
            client.Send(IdlePrompt);
            await log.WriteLineAsync($"{DateTime.Now:T} {key} has been idle with no question pending; nudged it to continue");
            orc.Changed();
        }
    }

    public bool IsLive(string key)
    {
        lock (_gate) return _live.ContainsKey(key);
    }

    /// <summary>The remembered tail of a session's messages and tool activity, or null when nothing was kept.</summary>
    public string? Transcript(string key)
    {
        lock (_gate) return _transcripts.TryGetValue(key, out var text) && text.Length > 0 ? text.ToString() : null;
    }

    /// <summary>
    /// Claims the next free issue for the profile, creates its worktree and starts its fx session with the worker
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

            // A remote host that cannot run the session yet (asleep, fx not installed there) claims nothing:
            // the next pass tries again, so bringing the host up is all it takes.
            if (target.IsRemote)
            {
                var (preOk, preError) = await target.PreflightAsync(profile.Pwd, ct);
                if (!preOk)
                {
                    await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: {preError}; not claiming an issue");
                    return false;
                }
            }
            var remotePort = target.IsRemote ? NextFreePort(usedPorts) : (int?)null;

            var claimed = await orc.ClaimAsync(settings, null, n => new CloudDoc
            {
                Id = $"managed-{Guid.NewGuid():N}",
                Local = true,
                Managed = true,
                ProfileId = profile.Id,
                Worktree = GitWorktree.PathOnHost(target, profile.Pwd, settings.Repo, n),
                Host = target.IsRemote ? target.Host : null,
                RepoFolder = target.IsRemote ? target.RepoFolder : null,
                McpPort = remotePort,
                CreatedAt = DateTimeOffset.UtcNow,
            }, ct);
            if (claimed is not int n)
            {
                await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: no free issue in {settings.Repo}");
                return false;
            }
            var key = LocalDoc.Key(settings.Repo, n);
            var path = GitWorktree.PathOnHost(target, profile.Pwd, settings.Repo, n);
            var (ok, error) = await GitWorktree.AddAsync(target, profile.Pwd, settings.Repo, n, ct);
            if (!ok)
            {
                await RollbackAsync(settings, n, key);
                await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: could not create the worktree for {settings.Repo}#{n}: {error}");
                return false;
            }
            AcpClient? client = null;
            try
            {
                Discard(key);   // a relaunch on this issue starts its transcript from nothing
                var (started, sessionMcpUrl) = StartClient(profile, key, path, target, remotePort);
                client = started;
                await client.InitializeAsync(ct);
                var sessionId = await client.NewSessionAsync(path, sessionMcpUrl, ct);
                lock (_gate) { _live[key] = client; _applied[key] = Clone(profile); }
                await SaveAcpSessionIdAsync(key, sessionId);
                client.Send(LocalWork.Prompt(settings, n, path, target.IsRemote ? target.RepoFolder : settings.Folder));
                TouchActivity(key);
                orc.Changed();
                await log.WriteLineAsync($"{DateTime.Now:T} started managed local agent {profile.Name} on {settings.Repo}#{n} in {target.Describe(path)} (acp session {sessionId})");
                return true;
            }
            catch (Exception e)
            {
                if (client is not null) { lock (_gate) _live.Remove(key); await client.DisposeAsync(); }
                Discard(key);
                await GitWorktree.RemoveAsync(target, path, n, deleteBranch: true, ct);
                await RollbackAsync(settings, n, key);
                await log.WriteLineAsync($"{DateTime.Now:T} could not start managed local agent {profile.Name} on {settings.Repo}#{n}: {e.Message}");
                return false;
            }
        }
        finally { orc.Claims.Release(); }
    }

    /// <summary>
    /// Reconnects to the fx session of a managed local session that has no live connection (after an agent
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
            await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: {key} has no resumable fx session, forgot it (worktree kept{(worktree is null ? "" : $" at {target.Describe(worktree)}")})");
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
            await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: {key} has no resumable fx session, forgot it (worktree kept at {target.Describe(worktree!)})");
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
            lock (_gate)
            {
                _live[key] = client;
                _applied[key] = Clone(profile);
                // The transcript before the restart is still in the session record: keep showing it, minus the
                // old call-id-only tool lines that no longer render usefully.
                var buffer = new StringBuilder();
                if (!string.IsNullOrEmpty(doc.Transcript)) buffer.Append(StripLegacyToolLines(doc.Transcript));
                _transcripts[key] = buffer;
            }
            // The turn that was running when the old process died does not restart by itself, so say what happened.
            client.Send(ResumePrompt);
            TouchActivity(key);
            orc.Changed();
            await log.WriteLineAsync($"{DateTime.Now:T} resumed managed local agent {profile.Name} on {key}");
        }
        catch (Exception e)
        {
            if (client is not null) await client.DisposeAsync();
            Discard(key);
            // The host went away mid-resume (transport died) rather than fx refusing: keep the session and
            // retry next pass. fx answering with an error means the saved session is really gone: forget it.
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
        TouchActivity(key);
        return true;
    }

    /// <summary>Drops a session's remembered transcript and applied profile. Nothing is kept once a session is over.</summary>
    public void Discard(string key)
    {
        lock (_gate)
        {
            _transcripts.Remove(key);
            _applied.Remove(key);
            _lastActivity.Remove(key);
            _idleNudges.Remove(key);
            foreach (var id in _toolSummaries.Keys.Where(k => k.StartsWith($"{key}»", StringComparison.Ordinal)).ToList())
                _toolSummaries.Remove(id);
            _lastEntryKind.Remove(key);
        }
    }

    private static AgentProfileDoc Clone(AgentProfileDoc p) => new()
    {
        Id = p.Id, Name = p.Name, Pwd = p.Pwd, Repo = p.Repo, Model = p.Model,
        Provider = p.Provider, Effort = p.Effort, PermissionMode = p.PermissionMode, Enabled = p.Enabled,
        Host = p.Host, RepoFolder = p.RepoFolder, MaxLiveSessions = p.MaxLiveSessions,
    };

    private static string ModeOf(string? mode) => mode is "ask" or "auto" or "full-access" ? mode : "full-access";

    /// <summary>
    /// Applies a profile edit to its running session: model, provider, effort and permission mode change on the
    /// live fx session (between turns), so editing a profile needs no restart. Working folder and repo belong to
    /// the session's worktree and claim, so they apply to its next session instead. A change that lands mid-turn
    /// is retried on the next pass.
    /// </summary>
    public async Task ApplyChangesAsync(AgentProfileDoc profile, string key)
    {
        AcpClient? client;
        AgentProfileDoc? applied;
        lock (_gate)
        {
            _live.TryGetValue(key, out client);
            _applied.TryGetValue(key, out applied);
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

        if (!string.IsNullOrWhiteSpace(profile.Model) && profile.Model != applied.Model)
            await TryAsync($"model {profile.Model}", () => client.SetConfigOptionAsync("model", profile.Model!, CancellationToken.None));
        if (!string.IsNullOrWhiteSpace(profile.Provider) && profile.Provider != applied.Provider)
            await TryAsync($"provider {profile.Provider}", () => client.SetConfigOptionAsync("provider", profile.Provider!, CancellationToken.None));
        if (!string.IsNullOrWhiteSpace(profile.Effort) && profile.Effort != applied.Effort)
            await TryAsync($"effort {profile.Effort}", () => client.SetConfigOptionAsync("effort", profile.Effort!, CancellationToken.None));
        if (ModeOf(profile.PermissionMode) != ModeOf(applied.PermissionMode))
            await TryAsync($"permission mode {ModeOf(profile.PermissionMode)}", () => client.SetModeAsync(ModeOf(profile.PermissionMode), CancellationToken.None));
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

    /// <summary>Starts the fx process for a session, locally or over ssh on the profile's host, and returns it
    /// with the MCP url the session should use: this machine's own, or the forwarded port on the host.</summary>
    private (AcpClient Client, string? McpUrl) StartClient(AgentProfileDoc profile, string key, string worktree, HostTarget target, int? remotePort)
    {
        void OnError(string error) { _ = log.WriteLineAsync($"{DateTime.Now:T} managed {key}: {error}"); orc.Changed(); }
        void OnTurnEnd() { TouchActivity(key); orc.Changed(); }
        var fxArgs = AcpClient.ArgsFor(profile.Model, profile.Provider, profile.Effort, profile.PermissionMode);
        if (!target.IsRemote)
            return (AcpClient.Start(FxPath, fxArgs, worktree, update => AppendUpdate(key, update), OnError, OnTurnEnd), mcpUrl);
        var port = remotePort ?? NextFreePort([]);
        var sessionUrl = RemoteMcpUrl(mcpUrl, port);
        var forward = sessionUrl is null ? null : ForwardSpec(mcpUrl, port);
        return (AcpClient.StartSsh(HostTarget.SshPath, target.Host!, fxArgs, worktree, forward,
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
        string? text;
        if (kind == "tool_call" && callId is not null)
        {
            var parts = ToolParts(update);
            lock (_gate) _toolSummaries[$"{key}»{callId}"] = parts;
            text = ToolLine(parts, null);
        }
        else if (kind == "tool_call_update" && callId is not null
            && update.TryGetProperty("status", out var s) && s.GetString() is "failed" or "completed")
        {
            bool found;
            (string Type, string Name, string? Command) parts;
            lock (_gate) found = _toolSummaries.TryGetValue($"{key}»{callId}", out parts);
            text = found ? ToolLine(parts, s.GetString()) : DescribeUpdate(update);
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
            _lastActivity[key] = DateTimeOffset.UtcNow;
            _idleNudges.Remove(key);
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
