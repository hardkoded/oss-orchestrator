using System.Text;
using System.Text.Json;

namespace OssOrchestrator.Agent;

/// <summary>
/// The local agents the orchestrator runs itself: one fx ACP session per enabled profile, each claiming the next
/// free issue of its repo and working in its own worktree. Sessions are started and resumed by the passes, can be
/// sent messages while they run, and their worktrees are removed when the session ends for good.
/// </summary>
public sealed class ManagedAgents(OrcContext orc, string? mcpUrl, TextWriter log)
{
    private readonly Dictionary<string, AcpClient> _live = [];
    private readonly Dictionary<string, StringBuilder> _transcripts = [];
    private readonly object _gate = new();

    /// <summary>Where the fx executable is. ORC_FX_PATH overrides the fx on the PATH.</summary>
    private static string FxPath => Environment.GetEnvironmentVariable("ORC_FX_PATH") ?? "fx";

    private const int TranscriptCap = 12000;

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
    /// prompt. Does nothing when the profile already has a session. A failed launch claims nothing: the session
    /// record, the in-progress label and the worktree are rolled back.
    /// </summary>
    public async Task LaunchAsync(AgentProfileDoc profile, RepoDoc settings, CancellationToken ct)
    {
        await orc.Claims.WaitAsync(ct);
        try
        {
            await orc.Local.WaitAsync(ct);
            try
            {
                var local = await orc.Store.LoadLocalAsync();
                if (local.Sessions.Values.Any(s => s.Managed && s.ProfileId == profile.Id)) return;
            }
            finally { orc.Local.Release(); }

            var claimed = await orc.ClaimAsync(settings, null, n => new CloudDoc
            {
                Id = $"managed-{Guid.NewGuid():N}",
                Local = true,
                Managed = true,
                ProfileId = profile.Id,
                Worktree = GitWorktree.PathFor(profile.Pwd, settings.Repo, n),
                CreatedAt = DateTimeOffset.UtcNow,
            }, ct);
            if (claimed is not int n)
            {
                await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: no free issue in {settings.Repo}");
                return;
            }
            var key = LocalDoc.Key(settings.Repo, n);
            var path = GitWorktree.PathFor(profile.Pwd, settings.Repo, n);
            var (ok, error) = await GitWorktree.AddAsync(settings.Folder, profile.Pwd, settings.Repo, n, ct);
            if (!ok)
            {
                await RollbackAsync(settings, n, key);
                await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: could not create the worktree for {settings.Repo}#{n}: {error}");
                return;
            }
            AcpClient? client = null;
            try
            {
                Discard(key);   // a relaunch on this issue starts its transcript from nothing
                client = StartClient(profile, key, path);
                await client.InitializeAsync(ct);
                var sessionId = await client.NewSessionAsync(path, mcpUrl, ct);
                lock (_gate) _live[key] = client;
                await SaveAcpSessionIdAsync(key, sessionId);
                client.Send(LocalWork.Prompt(settings, n, path));
                orc.Changed();
                await log.WriteLineAsync($"{DateTime.Now:T} started managed local agent {profile.Name} on {settings.Repo}#{n} in {path} (acp session {sessionId})");
            }
            catch (Exception e)
            {
                if (client is not null) { lock (_gate) _live.Remove(key); await client.DisposeAsync(); }
                Discard(key);
                await GitWorktree.RemoveAsync(settings.Folder, path, n, deleteBranch: true, ct);
                await RollbackAsync(settings, n, key);
                await log.WriteLineAsync($"{DateTime.Now:T} could not start managed local agent {profile.Name} on {settings.Repo}#{n}: {e.Message}");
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
        var worktree = string.IsNullOrEmpty(doc.Worktree) ? null : RepoPaths.Normalize(doc.Worktree);
        if (string.IsNullOrEmpty(doc.AcpSessionId) || string.IsNullOrEmpty(worktree) || !Directory.Exists(worktree))
        {
            Discard(key);
            await orc.ForgetAsync(key);
            await log.WriteLineAsync($"{DateTime.Now:T} local agent {profile.Name}: {key} has no resumable fx session, forgot it (worktree kept{(worktree is null ? "" : $" at {worktree}")})");
            return;
        }
        AcpClient? client = null;
        try
        {
            client = StartClient(profile, key, worktree!);
            await client.InitializeAsync(ct);
            await client.ResumeSessionAsync(doc.AcpSessionId, worktree!, ct);
            lock (_gate)
            {
                _live[key] = client;
                // The transcript before the restart is still in the session record: keep showing it.
                var buffer = new StringBuilder();
                if (!string.IsNullOrEmpty(doc.Transcript)) buffer.Append(doc.Transcript);
                _transcripts[key] = buffer;
            }
            orc.Changed();
            await log.WriteLineAsync($"{DateTime.Now:T} resumed managed local agent {profile.Name} on {key}");
        }
        catch (Exception e)
        {
            if (client is not null) await client.DisposeAsync();
            Discard(key);
            await orc.ForgetAsync(key);
            await log.WriteLineAsync($"{DateTime.Now:T} could not resume managed local agent {profile.Name} on {key}: {e.Message}. Forgot the session, kept its worktree at {worktree}");
        }
    }

    /// <summary>Sends a message to a running managed session. Null when it has no live connection.</summary>
    public bool? SendAsync(string key, string text)
    {
        AcpClient? client;
        lock (_gate) _live.TryGetValue(key, out client);
        if (client is null || client.SessionId is null) return null;
        client.Send(text);
        return true;
    }

    /// <summary>Drops a session's remembered transcript. Nothing is kept once a session is over.</summary>
    public void Discard(string key)
    {
        lock (_gate) _transcripts.Remove(key);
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

    private AcpClient StartClient(AgentProfileDoc profile, string key, string worktree) =>
        AcpClient.Start(FxPath,
            AcpClient.ArgsFor(profile.Model, profile.Provider, profile.Effort, profile.PermissionMode),
            worktree,
            update => AppendUpdate(key, update),
            error => { _ = log.WriteLineAsync($"{DateTime.Now:T} managed {key}: {error}"); orc.Changed(); },
            () => orc.Changed());

    private void AppendUpdate(string key, JsonElement parameters)
    {
        if (!parameters.TryGetProperty("update", out var update)) return;
        if (DescribeUpdate(update) is not { } text) return;
        lock (_gate)
        {
            if (!_transcripts.TryGetValue(key, out var buffer)) buffer = _transcripts[key] = new StringBuilder();
            buffer.Append(text);
            if (buffer.Length > TranscriptCap) buffer.Remove(0, buffer.Length - TranscriptCap);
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
            "tool_call" => $"· {Field("title") ?? Field("toolCallId") ?? "tool call"}\n",
            "tool_call_update" when Field("status") is "failed" or "completed" =>
                $"· {Field("title") ?? Field("toolCallId") ?? "tool call"} {Field("status")}\n",
            _ => null,
        };
    }
}
