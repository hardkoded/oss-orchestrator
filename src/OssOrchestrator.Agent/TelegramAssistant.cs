using System.Diagnostics;
using System.Text.Json;

namespace OssOrchestrator.Agent;

/// <summary>Answers what the user writes to the Telegram bot when it is not about a session.</summary>
public interface ITelegramAssistant
{
    /// <summary>The answer, and the conversation to continue with the next message. <paramref name="session"/> is null for a new one.</summary>
    Task<(string Answer, string? Session)> AskAsync(string prompt, string? session, CancellationToken ct);
}

/// <summary>
/// A Claude Code session on this machine, with the personal profile, that can look and not touch. Nobody is at a
/// terminal to approve, so a tool that is not in <see cref="ReadOnly"/> is refused: it reads the files under its
/// folder, runs the shell commands Claude Code knows to be read-only plus the git and gh ones named here, and reads
/// the web. It cannot write, edit or delete a file, run any other command (so no redirect, script or commit), or
/// change anything on GitHub, and it loads no MCP server and no project settings. <paramref name="alsoAllowed"/>
/// adds permission rules, such as Bash(gh pr merge:*), for a user who wants more.
/// </summary>
public sealed class ClaudeAssistant(string folder, IReadOnlyList<string>? alsoAllowed = null) : ITelegramAssistant
{
    /// <summary>What the session may do without asking. Everything else is refused.</summary>
    public static readonly IReadOnlyList<string> ReadOnly =
    [
        "Read", "Grep", "Glob", "WebFetch", "WebSearch",
        "Bash(git log:*)", "Bash(git diff:*)", "Bash(git show:*)", "Bash(git status:*)", "Bash(git blame:*)",
        "Bash(gh pr list:*)", "Bash(gh pr view:*)", "Bash(gh pr diff:*)", "Bash(gh pr checks:*)", "Bash(gh pr status:*)",
        "Bash(gh issue list:*)", "Bash(gh issue view:*)", "Bash(gh issue status:*)",
        "Bash(gh run list:*)", "Bash(gh run view:*)", "Bash(gh repo view:*)", "Bash(gh search:*)",
    ];

    /// <summary>Refused whatever else is allowed. git writes a file with --output, also from a read-only command.</summary>
    public static readonly IReadOnlyList<string> Never = ["Write", "Edit", "NotebookEdit", "Bash(*--output*)"];

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

    private const string Note = "The user wrote this from their phone, through the Telegram bot of the orchestrator (oss-orchestrator). "
        + "Your final message is sent back as one Telegram message in plain text: keep it short, with no markdown tables or headings. "
        + "Nobody can answer a question in the middle of your turn, so decide what you can, and ask in your final message when you must. "
        + "This session is read-only: you can read files, run read-only git and gh commands and read the web, and every tool that writes "
        + "a file, runs another command or changes GitHub is refused. When the user asks for a change, do not look for a way around that: "
        + "say what you would do, and that it has to be done from a terminal or the dashboard.";

    /// <summary>
    /// The arguments of one turn. In the default permission mode a print session refuses what is not allowed, and the
    /// user's settings alone apply, so a project in the folder cannot allow more. Pure.
    /// </summary>
    public static IReadOnlyList<string> Args(string prompt, string? session, IReadOnlyList<string>? alsoAllowed = null)
    {
        List<string> args =
        [
            "-p", prompt, "--output-format", "json", "--permission-mode", "default", "--setting-sources", "user", "--strict-mcp-config",
            "--append-system-prompt", Note,
            "--allowedTools", .. ReadOnly, .. alsoAllowed ?? [],
            "--disallowedTools", .. Never,
        ];
        if (!string.IsNullOrEmpty(session)) args.AddRange(["--resume", session]);
        return args;
    }

    /// <summary>The answer and the session of a turn's JSON output, or null when it is not one.</summary>
    public static (string Answer, string? Session)? Parse(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var answer = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var session = root.TryGetProperty("session_id", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            return (string.IsNullOrWhiteSpace(answer) ? "(Claude gave no answer.)" : answer.Trim(), session);
        }
        catch (JsonException) { return null; }
    }

    public async Task<(string Answer, string? Session)> AskAsync(string prompt, string? session, CancellationToken ct)
    {
        var (exit, output, error) = await RunAsync(Args(prompt, session, alsoAllowed), ct);
        // A conversation that is gone (cleaned up, or from another folder) starts over instead of failing every message.
        if (exit != 0 && session is not null && Parse(output) is null)
            (exit, output, error) = await RunAsync(Args(prompt, null, alsoAllowed), ct);
        if (Parse(output) is { } turn) return turn;
        return ($"Claude failed (exit {exit}).\n{Tail(error.Length > 0 ? error : output)}", session);

        static string Tail(string text) => text.Trim() is { Length: > 1500 } t ? t[^1500..] : text.Trim();
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("claude")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = folder,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // The orchestrator's own secrets stay with the orchestrator.
        foreach (var name in psi.Environment.Keys.Where(k => k.StartsWith("ORC_", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(name);
        psi.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude-personal");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("claude did not start");
        p.StandardInput.Close();
        try
        {
            var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = p.StandardError.ReadToEndAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token);
            return (p.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (-1, "", $"It did not finish in {(int)Timeout.TotalMinutes} minutes and was stopped.");
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
    }
}
