using System.Diagnostics;
using System.Text.Json;

namespace OssOrchestrator.Agent;

/// <summary>What a session's Herdr terminal is doing. Unknown means hc could not say, which is not the same as gone. NoAgent is a
/// live terminal with no agent in it (fx ended and left a shell), where typed text would run as shell commands. Errored is an agent
/// that stopped on an error and waits at its prompt.</summary>
public enum HerdrState { Unknown, Gone, NoAgent, Idle, Busy, Errored }

/// <summary>
/// Opens a local session as an fx tab in a space of the Herdr app, through the app's CLI (herdr-app). The
/// session is not managed: the fx process lives in the tab, where the user can watch and steer it, and it
/// reaches the orchestrator through the orc MCP server (claim_issue is skipped: the orchestrator claims for it).
/// </summary>
public static class HerdrTabs
{
    /// <summary>Where the herdr-app executable is. ORC_HERDR_APP_PATH overrides the one on the PATH.</summary>
    private static string AppPath => Environment.GetEnvironmentVariable("ORC_HERDR_APP_PATH") ?? "herdr-app";

    /// <summary>Where the fx executable is. ORC_FX_PATH overrides the fx on the PATH, as for the ACP sessions.</summary>
    private static string FxPath => Environment.GetEnvironmentVariable("ORC_FX_PATH") ?? "fx";

    /// <summary>The command line of an interactive fx session from a profile: the flags of its ACP launch, with the same
    /// permission mapping (an unknown mode becomes full-access there, as for a managed session). Pure.</summary>
    public static string[] FxArgv(AgentProfileDoc profile) =>
        [FxPath, .. AcpClient.ArgsFor(profile.Model, profile.Provider, profile.Effort, profile.PermissionMode).Skip(1)];

    /// <summary>The arguments of <c>herdr-app do tab.new</c>. The tab is not focused: the user is not moved to it. Pure.</summary>
    public static string[] TabNewArgs(string spaceId, string name, string folder, string[] argv, string task) =>
    [
        "do", "tab.new",
        "--name", name,
        "--space", spaceId,
        "--folder", folder,
        "--argv", JsonSerializer.Serialize(argv),
        "--task", task,
        "--focus", "false",
    ];

    /// <summary>The arguments of <c>herdr-app do tab.close</c>. Pure.</summary>
    public static string[] TabCloseArgs(string tabId) => ["do", "tab.close", "--id", tabId, "--confirmed", "true"];

    /// <summary>The id of the space with this name (case-insensitive) in the output of <c>herdr-app ls</c>, or null. Two spaces can share a
    /// name when they live on different machines: "machine/name" (for example "winbox-wsl/OSS") picks the one on that machine, and a
    /// space's own id picks it exactly. A bare name prefers the space on this computer. Pure.</summary>
    public static string? FindSpace(string lsJson, string name)
    {
        using var doc = JsonDocument.Parse(lsJson);
        if (!doc.RootElement.TryGetProperty("spaces", out var spaces) || spaces.ValueKind != JsonValueKind.Array) return null;
        var wanted = name.Trim();
        string? remoteByName = null;
        foreach (var space in spaces.EnumerateArray())
        {
            if (!space.TryGetProperty("id", out var id) || id.GetString() is not { } spaceId) continue;
            var spaceName = space.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
            var machine = space.TryGetProperty("machine", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (string.Equals(spaceId, wanted, StringComparison.Ordinal)) return spaceId;
            if (spaceName is not null && machine is not null && string.Equals($"{machine}/{spaceName}", wanted, StringComparison.OrdinalIgnoreCase)) return spaceId;
            if (spaceName is null || !string.Equals(spaceName, wanted, StringComparison.OrdinalIgnoreCase)) continue;
            // A bare name picks the space on this computer; one on another machine only when no local space has the name.
            if (machine is null) return spaceId;
            remoteByName ??= spaceId;
        }
        return remoteByName;
    }

    /// <summary>The id of the tab a <c>tab.new</c> reply names, or null when it names none. Pure.</summary>
    public static string? TabIdOf(string replyJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(replyJson);
            return doc.RootElement.TryGetProperty("tab", out var tab) && tab.ValueKind == JsonValueKind.String ? tab.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The terminal (hc address) a <c>tab.new</c> reply names, or null when it names none. Pure.</summary>
    public static string? TerminalIdOf(string replyJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(replyJson);
            return doc.RootElement.TryGetProperty("terminal", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { } terminal
                ? LocalTerminal(terminal) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The local hc address of a terminal. herdr-app prefixes a terminal with its machine when the Herdr app runs on
    /// another machine (for example "winbox-wsl/t3" from the Mac for this WSL machine), while hc on that machine
    /// addresses it without the machine ("t3"). Pure.
    /// </summary>
    public static string LocalTerminal(string terminal) => terminal[(terminal.LastIndexOf('/') + 1)..];

    /// <summary>The state from the output of <c>hc get</c>: a terminal that is gone makes hc exit non-zero and print the
    /// reason as JSON on stderr, not stdout. Pure.</summary>
    public static HerdrState StateOf(string stdout, string stderr)
    {
        var state = ParseState(stdout);
        return state == HerdrState.Unknown ? ParseState(stderr) : state;
    }

    /// <summary>What <c>hc get</c> says about a terminal. Pure.</summary>
    public static HerdrState ParseState(string getJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(getJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return HerdrState.Unknown;
            if (root.TryGetProperty("error", out var error))
                return error.ValueKind == JsonValueKind.Object && error.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "not_found"
                    ? HerdrState.Gone : HerdrState.Unknown;
            if (!root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String) return HerdrState.Unknown;
            // Only a state that means the terminal ended is Gone: a new or transient one is not known to be.
            if (state.GetString() is "finished" or "exited" or "killed" or "dead") return HerdrState.Gone;
            if (state.GetString() != "live") return HerdrState.Unknown;
            if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object) return HerdrState.NoAgent;
            // Done or idle wait for input, and so does an agent that stopped on an error. Working, blocked and any other status count as busy.
            var name = status.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            return name switch { "done" or "idle" => HerdrState.Idle, "error" => HerdrState.Errored, _ => HerdrState.Busy };
        }
        catch (JsonException) { return HerdrState.Unknown; }
    }

    /// <summary>The first terminal of a tab in the output of <c>herdr-app ls</c> as a local hc address, or null when the tab is not there. Pure.</summary>
    public static string? TerminalOfTab(string lsJson, string tabId)
    {
        try
        {
            using var doc = JsonDocument.Parse(lsJson);
            if (!doc.RootElement.TryGetProperty("spaces", out var spaces) || spaces.ValueKind != JsonValueKind.Array) return null;
            foreach (var space in spaces.EnumerateArray())
            {
                if (!space.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array) continue;
                foreach (var tab in tabs.EnumerateArray())
                {
                    if (!tab.TryGetProperty("id", out var id) || id.GetString() != tabId) continue;
                    if (tab.TryGetProperty("terminals", out var terminals) && terminals.ValueKind == JsonValueKind.Array)
                        foreach (var t in terminals.EnumerateArray())
                            if (t.TryGetProperty("terminal", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { } terminal) return LocalTerminal(terminal);
                    return null;
                }
            }
            return null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The terminal of a session: the one saved with it, else the one found in its tab (a session opened before the
    /// terminal was saved), else null.</summary>
    public static async Task<string?> TerminalOfAsync(CloudDoc doc, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(doc.HerdrTerminal)) return LocalTerminal(doc.HerdrTerminal);
        if (string.IsNullOrEmpty(doc.HerdrTab)) return null;
        try
        {
            var (code, stdout, _) = await RunAsync(["ls"], ct);
            return code == 0 ? TerminalOfTab(stdout, doc.HerdrTab) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }

    /// <summary>The tab name of a session.</summary>
    public static string TabName(string repo, int issue) => $"{repo[(repo.IndexOf('/') + 1)..]}#{issue}";

    /// <summary>Where the hc executable is. ORC_HC_PATH overrides the hc on the PATH.</summary>
    private static string HcPath => Environment.GetEnvironmentVariable("ORC_HC_PATH") ?? "hc";

    /// <summary>
    /// Opens the tab and returns its id and terminal (each empty when the reply names none), or the reason it did not open. The task is the
    /// worker prompt, which the app sends to fx once it is ready.
    /// </summary>
    public static async Task<(bool Ok, string TabOrError, string Terminal)> OpenAsync(AgentProfileDoc profile, string repo, int issue, string worktree, string task, CancellationToken ct)
    {
        if (AgentBackend.IsOpenCode(profile)) return (false, "Herdr tabs run fx only, not opencode", "");
        try
        {
            var (lsCode, lsOut, lsErr) = await RunAsync(["ls"], ct);
            if (lsCode != 0) return (false, $"herdr-app ls failed (is the Herdr app open?): {lsErr.Trim()}{lsOut.Trim()}", "");
            var space = FindSpace(lsOut, profile.HerdrSpace ?? "");
            if (space is null) return (false, $"the Herdr app has no space named {profile.HerdrSpace}", "");
            var (code, stdout, stderr) = await RunAsync(TabNewArgs(space, TabName(repo, issue), worktree, FxArgv(profile), task), ct);
            // A reply without a terminal still opens the tab, but messages and the merge cleanup cannot reach it: say so.
            if (code == 0 && TerminalIdOf(stdout) is null) Console.Out.WriteLine($"{DateTime.Now:T} herdr-app tab.new for {TabName(repo, issue)} named no terminal: messages to it will be queued for get_messages");
            return code == 0 ? (true, TabIdOf(stdout) ?? "", TerminalIdOf(stdout) ?? "") : (false, $"herdr-app tab.new failed: {stderr.Trim()}{stdout.Trim()}", "");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or JsonException) { return (false, $"herdr-app did not run: {e.Message}", ""); }
    }

    /// <summary>Closes a session's tab, and the fx in it. True when the tab is closed or was already gone; false when the app
    /// refused, could not be run or took more than 30 seconds.</summary>
    public static async Task<bool> CloseAsync(string tabId, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var (code, stdout, stderr) = await RunAsync(TabCloseArgs(tabId), limit.Token);
            return code == 0 || (stdout + stderr).Contains("not_found", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { return false; }
    }

    /// <summary>Types a message into a session's terminal and presses Enter (hc waits while the user is typing, so it never
    /// lands in the middle of their words). False when hc cannot reach the terminal.</summary>
    public static async Task<bool> SendAsync(string terminal, string text, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var (code, _, _) = await RunAsync(HcPath, ["send", LocalTerminal(terminal), "--", text], limit.Token);
            return code == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { return false; }
    }

    /// <summary>What a session's terminal shows now, or null when hc cannot read it.</summary>
    public static async Task<string?> ReadAsync(string terminal, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var (code, stdout, _) = await RunAsync(HcPath, ["read", LocalTerminal(terminal)], limit.Token);
            return code == 0 ? stdout : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { return null; }
    }

    /// <summary>The state of a session's terminal. A call that fails or takes more than 30 seconds is <see cref="HerdrState.Unknown"/>,
    /// never Gone: a hung or restarting hc must not end a session.</summary>
    public static async Task<HerdrState> StateAsync(string terminal, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var (_, stdout, stderr) = await RunAsync(HcPath, ["get", LocalTerminal(terminal)], limit.Token);
            return StateOf(stdout, stderr);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { return HerdrState.Unknown; }
    }

    private static Task<(int Code, string Out, string Err)> RunAsync(IEnumerable<string> args, CancellationToken ct) => RunAsync(AppPath, args, ct);

    private static async Task<(int Code, string Out, string Err)> RunAsync(string program, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{program} did not start");
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            // A call that is given up on must not go on: a late hc send would type the text after its caller moved on.
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* it ended meanwhile */ }
            throw;
        }
        return (p.ExitCode, await stdout, await stderr);
    }
}
