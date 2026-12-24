using System.Diagnostics;

namespace OssOrchestrator.Agent;

/// <summary>A session on an issue. For a cloud one, Id and Url are the claude.ai session the routine returned.</summary>
public sealed class CloudDoc
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>True for a local agent that claimed the issue through the MCP server. It has no Url.</summary>
    public bool Local { get; set; }
    /// <summary>What a local agent asked the user.</summary>
    public string? Question { get; set; }
    /// <summary>Messages a local agent has not read yet. It cannot be sent to, so it asks for them.</summary>
    public List<string> Messages { get; set; } = [];
    /// <summary>True for a local session the orchestrator itself started over ACP (see ManagedAgents). It can be sent to.</summary>
    public bool Managed { get; set; }
    /// <summary>True for a local session the orchestrator opened as a Claude Code tab in the Herdr app (see HerdrTabs).
    /// It reaches the orchestrator through the MCP server like a hand-started one, so it is not Managed.</summary>
    public bool Herdr { get; set; }
    /// <summary>The Herdr tab of a Herdr session.</summary>
    public string? HerdrTab { get; set; }
    /// <summary>The terminal (an hc address such as t4s) of a Herdr session's tab. Messages are typed into it.</summary>
    public string? HerdrTerminal { get; set; }
    /// <summary>The id of the local agent profile that owns this session (see AgentProfileDoc).</summary>
    public string? ProfileId { get; set; }
    /// <summary>The worktree the session works in, as its machine knows it. The orchestrator creates it before the session and removes it when the session ends.</summary>
    public string? Worktree { get; set; }
    /// <summary>The SSH destination the session runs on, snapshotted at launch. Null runs on the agent's machine.</summary>
    public string? Host { get; set; }
    /// <summary>The clone of the repo on Host, snapshotted at launch, so cleanup works after the profile changes.</summary>
    public string? RepoFolder { get; set; }
    /// <summary>The loopback port on Host that forwards to the orc MCP server, for this session's ssh connection.
    /// Reused on resume so the session's saved MCP server keeps pointing at a live forward.</summary>
    public int? McpPort { get; set; }
    /// <summary>The ACP session id fx assigned, so the session can be resumed after an agent restart.</summary>
    public string? AcpSessionId { get; set; }
    /// <summary>When a managed worker was asked to clean up after its PR merged (see MergeCleanup).</summary>
    public DateTimeOffset? CleanupSentAt { get; set; }
    /// <summary>The tail of what the agent said and did, as the dashboard shows it. Only kept for managed sessions.</summary>
    public string? Transcript { get; set; }
    /// <summary>The newest request of a cloud worker for local help (see HelpDesk).</summary>
    public HelpDoc? Help { get; set; }
    /// <summary>When the user asked to move this cloud session to local while every local slot was taken. It moves when one frees up.</summary>
    public DateTimeOffset? LocalQueuedAt { get; set; }
    /// <summary>Why a queued move to local failed, until the user tries again.</summary>
    public string? LocalMoveError { get; set; }
}

/// <summary>Starts cloud sessions by firing the routine, and sends messages to running ones.</summary>
public static class CloudSessions
{
    /// <summary>The routine that holds the repos and the worker prompt. Its URL and trigger are fixed.</summary>
    private const string RoutineFireUrl = "https://api.anthropic.com/v1/claude_code/routines/trig_01RwJHyFQQigx4yDhVwN7Q93/fire";

    /// <summary>
    /// Starts a session by firing the routine. The routine clones all repos and holds the worker prompt, so the
    /// payload only names the issue. The token comes from ORC_ROUTINE_TOKEN in the user environment, never from a file.
    /// </summary>
    public static async Task<CloudDoc> LaunchRoutineAsync(string repo, int issue, CancellationToken ct, string? note = null)
    {
        var token = Environment.GetEnvironmentVariable("ORC_ROUTINE_TOKEN", EnvironmentVariableTarget.User)
            ?? Environment.GetEnvironmentVariable("ORC_ROUTINE_TOKEN")
            ?? throw new InvalidOperationException("ORC_ROUTINE_TOKEN is not set");

        // A broken help file must not stop a launch; the pass logs it.
        string? help = null;
        try { help = HelpRequest.Note(repo, HelpRequest.Load(HelpRequest.DefaultPath)); }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { }
        note = string.Join(' ', new[] { note, help }.Where(part => part is not null));

        using var http = new System.Net.Http.HttpClient();
        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, RoutineFireUrl);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("anthropic-beta", "experimental-cc-routine-2026-04-01");
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = System.Net.Http.Json.JsonContent.Create(new { text = $"Repo: {repo}. Issue #{issue}. {note}".TrimEnd() });

        using var res = await http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"routine fire for {repo}#{issue} failed: {(int)res.StatusCode} {body}");

        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var id = doc.RootElement.GetProperty("claude_code_session_id").GetString() ?? "";
        var url = doc.RootElement.GetProperty("claude_code_session_url").GetString() ?? "";
        return new CloudDoc { Id = id, Url = url, CreatedAt = DateTimeOffset.UtcNow };
    }

    /// <summary>
    /// What a session is told when it takes over an issue that another session worked on. When the earlier session
    /// already opened a PR, the note names it, so the new session continues it and does not look for one.
    /// </summary>
    public static string HandoverNote(int issue, PrInfo? pr = null)
    {
        var existing = pr is null
            ? $"Look for an open PR for it and for a fix/{issue} or fix/{issue}-* branch on origin. If there is one, continue on that branch and do not open a second PR. "
            : $"It already has an open PR: #{pr.Number} ({pr.Url}). Check out its branch and continue on it. Do not open a second PR. "
              + "Read its review comments and checks before you change anything. If you push new commits, the merge marker must name the new head commit.";
        return $"Another session worked on issue #{issue} before you. {existing} "
            + "If your worktree already has changes or commits, they are unfinished work of an earlier session: look at them before you discard anything.";
    }

    /// <summary>The message that tells a cloud worker to stop, when its issue is released from the dashboard.</summary>
    public static string StopMessage(string repo, int issue) =>
        $"Stop working on issue #{issue} of {repo} now: the user released it from the orchestrator, so the user will manage it from here. "
        + "Do not make further changes or pushes, and leave any existing PR as it is. Confirm that you have stopped.";

    /// <summary>
    /// Sends a message to a running cloud session (claude -p --cloud). The CLI takes the cse_ form of the id,
    /// which shares its suffix with the session_ id the dashboard stores. The sessions belong to the personal account,
    /// so the CLI always runs with that profile, whatever the shell uses.
    /// </summary>
    public static async Task<bool> SendAsync(string sessionId, string text, CancellationToken ct)
    {
        var id = sessionId.StartsWith("session_", StringComparison.Ordinal) ? "cse_" + sessionId["session_".Length..] : sessionId;
        var psi = new ProcessStartInfo("claude") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in new[] { "-p", text, "--cloud", id }) psi.ArgumentList.Add(a);
        psi.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude-personal");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("claude did not start");
        p.StandardInput.Close();
        await p.StandardOutput.ReadToEndAsync(ct);
        var stderr = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode == 0) return true;
        // Warnings come first and are long. Without them the capped log line shows the real error.
        var error = string.Join('\n', stderr.Split('\n').Where(line => !line.StartsWith("Warning:", StringComparison.Ordinal))).Trim();
        throw error.Contains("Session not found", StringComparison.OrdinalIgnoreCase)
            ? new CloudSessionGoneException(error)
            : new InvalidOperationException(error);
    }
}

/// <summary>The cloud session no longer exists, so a message cannot reach it.</summary>
public sealed class CloudSessionGoneException(string message) : Exception(message);
