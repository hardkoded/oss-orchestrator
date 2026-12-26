using System.Diagnostics;

namespace OssOrchestrator.Agent;

/// <summary>Labels the orchestrator reads and writes on issues.</summary>
public static class IssueLabels
{
    /// <summary>Set when a session starts on the issue, so it is not offered again.</summary>
    public const string InProgress = "in-progress";

    /// <summary>Set by a cloud worker when it has asked a question on the issue. The worker removes it once it has the answer.</summary>
    public const string NeedsAnswer = "needs-answer";

    /// <summary>Set by a cloud worker while it waits for another issue or PR of the repo, named in a blocked-by comment. The agent removes it when the blocker is merged or closed.</summary>
    public const string WaitingOn = "waiting-on";

    /// <summary>Set by a person. The issue is shown on the dashboard but the orchestrator never takes it.</summary>
    public const string Blocked = "blocked";

    /// <summary>Set by a person, on GitHub or from the dashboard. The orchestrator takes the issue before every other one.</summary>
    public const string TopPriority = "top-priority";

    /// <summary>Set by a cloud worker that asks for local help. The agent removes it once the worker has the answer.</summary>
    public const string NeedsLocal = "needs-local";

    /// <summary>When the top-priority label was last added, or null when the history does not show it. Label names ignore case on GitHub.</summary>
    public static DateTimeOffset? TopPrioritySince(IEnumerable<(string Event, string Label, DateTimeOffset At)> labelHistory) =>
        labelHistory.Where(h => h.Event == "labeled" && h.Label.Equals(TopPriority, StringComparison.OrdinalIgnoreCase))
            .Select(h => (DateTimeOffset?)h.At).LastOrDefault();

    /// <summary>Adds the in-progress label. Labels are used instead of assignees so no one is shown as the owner.</summary>
    public static Task MarkInProgressAsync(string folder, int issue, CancellationToken ct) =>
        EditAsync(folder, issue, "--add-label", InProgress, ct);

    /// <summary>Removes the in-progress label once the issue's PR is merged or closed.</summary>
    public static Task RemoveInProgressAsync(string folder, int issue, CancellationToken ct) =>
        EditAsync(folder, issue, "--remove-label", InProgress, ct);

    /// <summary>Adds the waiting-on label for a worker that named its blockers without it. A repo may not have the label yet.</summary>
    public static async Task MarkWaitingOnAsync(string folder, int issue, CancellationToken ct)
    {
        await RunAsync(folder, ct, "label", "create", WaitingOn);   // fails when the label is already there
        await EditAsync(folder, issue, "--add-label", WaitingOn, ct);
    }

    /// <summary>Adds the needs-answer label for a local agent that asked a question.</summary>
    public static async Task MarkNeedsAnswerAsync(string folder, int issue, CancellationToken ct)
    {
        await RunAsync(folder, ct, "label", "create", NeedsAnswer);   // fails when the label is already there
        await EditAsync(folder, issue, "--add-label", NeedsAnswer, ct);
    }

    /// <summary>Names the blockers of a local agent in a comment, then adds the waiting-on label.</summary>
    public static async Task MarkBlockedByAsync(string folder, int issue, IReadOnlyList<int> blockers, CancellationToken ct)
    {
        var body = $"{string.Join('\n', blockers.Select(n => $"<!-- orc:blocked-by #{n} -->"))}\nWaiting on {string.Join(", ", blockers.Select(n => $"#{n}"))}.";
        var (exitCode, stderr) = await RunAsync(folder, ct, "issue", "comment", issue.ToString(), "--body", body);
        if (exitCode != 0) throw new InvalidOperationException($"could not comment on #{issue}: {stderr.Trim()}");
        await MarkWaitingOnAsync(folder, issue, ct);
    }

    /// <summary>Removes the needs-answer label, once the question is over.</summary>
    public static Task RemoveNeedsAnswerAsync(string folder, int issue, CancellationToken ct) =>
        EditAsync(folder, issue, "--remove-label", NeedsAnswer, ct);

    /// <summary>Removes the waiting-on label once the worker has been told its blocker is done.</summary>
    public static Task RemoveWaitingOnAsync(string folder, int issue, CancellationToken ct) =>
        EditAsync(folder, issue, "--remove-label", WaitingOn, ct);

    /// <summary>Removes the needs-local label once the help request is answered.</summary>
    public static Task RemoveNeedsLocalAsync(string folder, int issue, CancellationToken ct) =>
        EditAsync(folder, issue, "--remove-label", NeedsLocal, ct);

    /// <summary>Adds the blocked label, set by a dashboard Park or Release, so the orchestrator never takes the issue again. A repo may not have the label yet.</summary>
    public static async Task MarkBlockedAsync(string folder, int issue, CancellationToken ct)
    {
        await RunAsync(folder, ct, "label", "create", Blocked);   // fails when the label is already there
        await EditAsync(folder, issue, "--add-label", Blocked, ct);
    }

    /// <summary>Removes the blocked label, set by a dashboard Unblock, so the issue can be taken again.</summary>
    public static Task RemoveBlockedAsync(string folder, int issue, CancellationToken ct) =>
        EditAsync(folder, issue, "--remove-label", Blocked, ct);

    /// <summary>Adds the top-priority label, set by the dashboard. A repo may not have the label yet.</summary>
    public static async Task MarkTopPriorityAsync(string folder, int issue, CancellationToken ct)
    {
        await RunAsync(folder, ct, "label", "create", TopPriority);   // fails when the label is already there
        await EditAsync(folder, issue, "--add-label", TopPriority, ct);
    }

    /// <summary>Parks an issue whose question waits while the user sleeps: blocked, so nothing takes it, and sleeping-blocked, so the agent knows to free it. Blocked goes last, so a failure never leaves a parked issue that nothing frees.</summary>
    public static async Task MarkSleepingBlockedAsync(string folder, int issue, CancellationToken ct)
    {
        await RunAsync(folder, ct, "label", "create", SleepSchedule.IssueLabel);   // fails when the label is already there
        await EditAsync(folder, issue, "--add-label", SleepSchedule.IssueLabel, ct);
        await MarkBlockedAsync(folder, issue, ct);
    }

    /// <summary>Frees an issue parked for the night.</summary>
    public static async Task WakeAsync(string folder, int issue, CancellationToken ct)
    {
        await RemoveBlockedAsync(folder, issue, ct);
        await EditAsync(folder, issue, "--remove-label", SleepSchedule.IssueLabel, ct);
    }

    /// <summary>Removes the top-priority label, so the issue waits its turn again.</summary>
    public static Task RemoveTopPriorityAsync(string folder, int issue, CancellationToken ct) =>
        EditAsync(folder, issue, "--remove-label", TopPriority, ct);

    private static async Task EditAsync(string folder, int issue, string flag, string label, CancellationToken ct)
    {
        var (exitCode, stderr) = await RunAsync(folder, ct, "issue", "edit", issue.ToString(), flag, label);
        if (exitCode != 0) throw new InvalidOperationException($"could not change label on #{issue}: {stderr.Trim()}");
    }

    private static async Task<(int ExitCode, string Error)> RunAsync(string folder, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("gh") { RedirectStandardOutput = true, RedirectStandardError = true };
        GhEnv.Apply(psi, folder);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("gh did not start");
        var stderr = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, stderr);
    }
}
