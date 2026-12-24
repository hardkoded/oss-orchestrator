using System.Diagnostics;
using System.Text.Json;

namespace OssOrchestrator.Agent;

/// <summary>
/// Opens a local session as a Claude Code tab in a space of the Herdr app, through the app's CLI (herdr-app). The
/// session is not managed: the Claude Code process lives in the tab, where the user can watch and steer it, and it
/// reaches the orchestrator through the orc MCP server (claim_issue is skipped: the orchestrator claims for it).
/// </summary>
public static class HerdrTabs
{
    /// <summary>Where the herdr-app executable is. ORC_HERDR_APP_PATH overrides the one on the PATH.</summary>
    private static string AppPath => Environment.GetEnvironmentVariable("ORC_HERDR_APP_PATH") ?? "herdr-app";

    /// <summary>The Claude Code command line of a profile. Pure. The permission mode maps as the fx one does:
    /// full-access skips every prompt (nobody answers them in a background tab), auto uses Claude's auto mode.</summary>
    public static string[] ClaudeArgv(AgentProfileDoc profile)
    {
        var argv = new List<string> { "claude" };
        if (!string.IsNullOrWhiteSpace(profile.Model)) argv.AddRange(["--model", profile.Model.Trim()]);
        if (!string.IsNullOrWhiteSpace(profile.Effort)) argv.AddRange(["--effort", profile.Effort.Trim()]);
        switch (profile.PermissionMode)
        {
            case "auto": argv.AddRange(["--permission-mode", "auto"]); break;
            case null or "" or "full-access": argv.Add("--dangerously-skip-permissions"); break;
            // "ask", and any value this does not know: never skip the prompts by accident.
            default: break;
        }
        return [.. argv];
    }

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

    /// <summary>The id of the space with this name (case-insensitive) in the output of <c>herdr-app ls</c>, or null. Pure.</summary>
    public static string? FindSpace(string lsJson, string name)
    {
        using var doc = JsonDocument.Parse(lsJson);
        if (!doc.RootElement.TryGetProperty("spaces", out var spaces) || spaces.ValueKind != JsonValueKind.Array) return null;
        foreach (var space in spaces.EnumerateArray())
            if (space.TryGetProperty("name", out var n) && string.Equals(n.GetString(), name.Trim(), StringComparison.OrdinalIgnoreCase)
                && space.TryGetProperty("id", out var id))
                return id.GetString();
        return null;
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

    /// <summary>The tab name of a session.</summary>
    public static string TabName(string repo, int issue) => $"{repo[(repo.IndexOf('/') + 1)..]}#{issue}";

    /// <summary>
    /// Opens the tab and returns its id (empty when the reply names none), or the reason it did not open. The task is the
    /// worker prompt, which the app sends to Claude Code once it is ready.
    /// </summary>
    public static async Task<(bool Ok, string TabOrError)> OpenAsync(AgentProfileDoc profile, string repo, int issue, string worktree, string task, CancellationToken ct)
    {
        try
        {
            var (lsCode, lsOut, lsErr) = await RunAsync(["ls"], ct);
            if (lsCode != 0) return (false, $"herdr-app ls failed (is the Herdr app open?): {lsErr.Trim()}{lsOut.Trim()}");
            var space = FindSpace(lsOut, profile.HerdrSpace ?? "");
            if (space is null) return (false, $"the Herdr app has no space named {profile.HerdrSpace}");
            var (code, stdout, stderr) = await RunAsync(TabNewArgs(space, TabName(repo, issue), worktree, ClaudeArgv(profile), task), ct);
            return code == 0 ? (true, TabIdOf(stdout) ?? "") : (false, $"herdr-app tab.new failed: {stderr.Trim()}{stdout.Trim()}");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or JsonException) { return (false, $"herdr-app did not run: {e.Message}"); }
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(AppPath) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("herdr-app did not start");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await stdout, await stderr);
    }
}
