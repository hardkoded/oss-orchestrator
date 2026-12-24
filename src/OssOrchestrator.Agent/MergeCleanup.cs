namespace OssOrchestrator.Agent;

public enum CleanupStep { Send, Wait, End }

/// <summary>
/// A managed local worker whose PR was merged is asked to clean up before its session ends and its worktree goes:
/// only the worker knows what it started and made outside the worktree.
/// </summary>
public static class MergeCleanup
{
    /// <summary>A worker that is still busy this long after the message is ended anyway, so it does not hold its slot.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(15);

    /// <summary>How long a Herdr tab's "idle" is ignored after the message: it has not started the turn yet.</summary>
    public static readonly TimeSpan HerdrSettle = TimeSpan.FromSeconds(90);

    public static CleanupStep Next(bool merged, bool live, bool idle, DateTimeOffset? sentAt, DateTimeOffset now) =>
        !merged || !live ? CleanupStep.End
        : sentAt is not { } sent ? CleanupStep.Send
        : idle || now - sent >= Limit ? CleanupStep.End
        : CleanupStep.Wait;

    public static string Prompt(string key) =>
        $"The PR of {key} is merged, so your work is done. Clean up now: stop the processes you started, delete the temporary " +
        "clones, worktrees and files you made outside your worktree (for example under /tmp), and delete the build output in your " +
        "worktree. Remove only what you created yourself. Leave your worktree itself: the orchestrator removes it. " +
        "Then end your turn, without calling get_messages again.";
}
