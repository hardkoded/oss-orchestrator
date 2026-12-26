using OssOrchestrator.Web.Data;

namespace OssOrchestrator.Web;

/// <summary>Plain words for the commands the dashboard queued.</summary>
public static class Activity
{
    private static readonly string[] Problems = ["could not", "unknown", "missing", "limit must", "max sessions must", "dry run"];

    public static string Describe(CommandDoc c)
    {
        var repo = c.Repo is null ? "" : c.Repo[(c.Repo.IndexOf('/') + 1)..];
        var issue = $"{repo} #{c.Issue}";
        // A value read back from the database is a JSON element, so it is compared as text.
        var value = c.Value?.ToString();
        return c.Type switch
        {
            "pause_all" => "Pause new work",
            "resume_all" => "Resume new work",
            "pause" => $"Pause {repo}",
            "resume" => $"Resume {repo}",
            "auto" => $"{(string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ? "Take" : "Stop taking")} new issues from {repo}",
            "copilot_review" => $"{(string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ? "Wait for" : "Stop waiting for")} Copilot review before auto-merging",
            "switch_texts" => "Set the texts that switch a local session to the cloud",
            "sleep_schedule" => "Set the sleeping schedule",
            "dismiss_slept" => $"Dismiss {repo} PR #{c.Issue}",
            "limit" => $"Set work slots to {value}",
            "sessions" => $"Set max sessions to {value}",
            "ignore" => $"Ignore {issue}",
            "restore" => $"Restore {issue}",
            "block_session" => $"Park {issue}",
            "unblock" => $"Return {issue} to the queue",
            "release" => $"Release {issue}",
            "message" => $"Message {issue}",
            "to_cloud" => $"Switch {issue} to cloud",
            "to_local" => $"Switch {issue} to local",
            "help_approve" => $"Approve local help for {issue}",
            "help_decline" => $"Decline local help for {issue}",
            "prioritize" => $"Make {issue} top priority",
            "unprioritize" => $"Remove top priority from {issue}",
            "refresh" => "Check now",
            _ => c.Type,
        };
    }

    /// <summary>True when the agent accepted the command and does it later.</summary>
    public static bool Queued(CommandDoc c) => c.Type == "to_local" && (c.Result?.StartsWith("queued ", StringComparison.Ordinal) ?? false);

    /// <summary>The agent's result, only when it says the command did not do what was asked.</summary>
    public static string? Problem(CommandDoc c) =>
        c.Result is { } result && Problems.Any(p => result.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ? result : null;
}
