namespace OssOrchestrator.Agent;

/// <summary>
/// A failed GitHub read says nothing about a session, so what the last published state knew about it is kept.
/// </summary>
public static class StaleSessions
{
    /// <summary>The status of a cloud session. A label list that was not read (null) leaves the last status standing.</summary>
    public static string Status(int issue, IReadOnlySet<int>? needsAnswer, IReadOnlySet<int>? waitingOn, SessionStatus? last)
    {
        if (needsAnswer?.Contains(issue) ?? last?.Status == "blocked") return "blocked";
        if (waitingOn?.Contains(issue) ?? last?.Status == "waiting") return "waiting";
        return "cloud";
    }

    /// <summary>The last known PR of a session, for a repo whose open PRs were not read.</summary>
    public static PrInfo? LastPr(SessionStatus? last) =>
        last is { PrNumber: int number, PrUrl: string url }
            ? new PrInfo(number, url, last.Issue, last.PrDraft, last.PrMergeable ?? "UNKNOWN", last.PrStatus)
            : null;
}
