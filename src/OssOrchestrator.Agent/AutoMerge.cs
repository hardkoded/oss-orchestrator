using System.Text.Json;

namespace OssOrchestrator.Agent;

/// <summary>
/// Which PRs the agent loop squash-merges. A worker decides whether the user has to merge; when not, it adds the
/// <see cref="Label"/> label and comments the marker with the commit it judged. Everything else is checked here.
/// While the user sleeps, every PR of theirs that passes the checks below is merged, marked ready or not: the
/// label and the marker do not apply then, and a person writing after the last commit (not after a marker) holds the PR.
/// </summary>
public static class AutoMerge
{
    public const string Label = "ready-to-merge";

    public const string CopilotLogin = "copilot-pull-request-reviewer";

    private static readonly System.Text.RegularExpressions.Regex Marker = new(@"<!-- orc:ready-to-merge ([0-9a-f]{40}) -->");

    /// <summary>Everything <see cref="Refusal"/> reads, in one call.</summary>
    public const string Query = """
        query($owner: String!, $name: String!, $number: Int!) {
          viewer { login }
          repository(owner: $owner, name: $name) {
            defaultBranchRef { name }
            pullRequest(number: $number) {
              isDraft isCrossRepository mergeable reviewDecision baseRefName headRefOid
              author { login }
              labels(first: 100) { nodes { name } }
              comments(last: 100) { nodes { body createdAt author { login __typename } } }
              reviews(last: 100) { nodes { submittedAt commit { oid } author { login __typename } } }
              reviewThreads(first: 100) { totalCount nodes { isResolved } }
              commits(last: 1) { nodes { commit { oid committedDate statusCheckRollup { contexts(first: 100) {
                totalCount nodes { ... on CheckRun { status conclusion } ... on StatusContext { state } } } } } } }
            }
          }
        }
        """;

    /// <summary>
    /// Why the PR of a <see cref="Query"/> answer is not merged, or null and the commit to merge. With
    /// <paramref name="byUser"/> the user asked for this merge, so the label and the marker do not apply and a person
    /// who wrote on it does not hold it: the user read that.
    /// </summary>
    public static (string? Reason, string Head) Refusal(JsonElement answer, bool requireCopilotReview = false, bool sleeping = false, bool byUser = false)
    {
        var data = answer.GetProperty("data");
        var viewer = data.GetProperty("viewer").GetProperty("login").GetString();
        var repo = data.GetProperty("repository");
        var pr = repo.GetProperty("pullRequest");
        var head = Text(pr, "headRefOid") ?? "";
        (string?, string) No(string reason) => (reason, head);

        if (Login(pr) != viewer) return No("someone else opened it");
        if (!sleeping && !byUser && !Nodes(pr, "labels").Any(l => Text(l, "name") == Label)) return No($"it has no {Label} label");
        if (pr.GetProperty("isDraft").GetBoolean()) return No("it is a draft");
        if (pr.GetProperty("isCrossRepository").GetBoolean()) return No("it comes from a fork");
        if (Text(pr, "baseRefName") != Text(repo.GetProperty("defaultBranchRef"), "name")) return No("it does not target the default branch");
        if (Text(pr, "mergeable") != "MERGEABLE") return No($"GitHub says {Text(pr, "mergeable")} to mergeable");
        if (Text(pr, "reviewDecision") == "CHANGES_REQUESTED") return No("changes were requested");

        if (!sleeping && !byUser)
        {
            // Only the newest marker of the viewer counts: anyone can write a comment.
            var marked = Nodes(pr, "comments")
                .Where(c => Login(c) == viewer)
                .Select(c => (Match: Marker.Match(Text(c, "body") ?? ""), At: c.GetProperty("createdAt").GetDateTimeOffset()))
                .Where(c => c.Match.Success)
                .OrderBy(c => c.At)
                .LastOrDefault();
            if (marked.Match is null) return No("no comment says which commit is ready");
            if (marked.Match.Groups[1].Value != head) return No("it changed after it was marked ready");

            var spoke = Nodes(pr, "comments").Select(c => (Item: c, Stamp: "createdAt"))
                .Concat(Nodes(pr, "reviews").Select(r => (Item: r, Stamp: "submittedAt")))
                .Any(x => Login(x.Item) is { } login && login != viewer
                    && Text(x.Item.GetProperty("author"), "__typename") != "Bot"
                    && x.Item.GetProperty(x.Stamp).TryGetDateTimeOffset(out var at) && at > marked.At);
            if (spoke) return No("a person wrote on it after it was marked ready");
        }

        if (sleeping)
        {
            var committed = Nodes(pr, "commits").Select(n => n.GetProperty("commit")).FirstOrDefault() is { ValueKind: JsonValueKind.Object } c0
                && c0.TryGetProperty("committedDate", out var d) && d.TryGetDateTimeOffset(out var when) ? when : (DateTimeOffset?)null;
            var said = committed is { } since && Nodes(pr, "comments").Select(c => (Item: c, Stamp: "createdAt"))
                .Concat(Nodes(pr, "reviews").Select(r => (Item: r, Stamp: "submittedAt")))
                .Any(x => Login(x.Item) is { } login && login != viewer
                    && Text(x.Item.GetProperty("author"), "__typename") != "Bot"
                    && x.Item.GetProperty(x.Stamp).TryGetDateTimeOffset(out var at) && at > since);
            if (said) return No("a person wrote on it after its last commit");
        }

        // Copilot reviews a minute or two after a push; until it has, its threads do not exist yet. A setting
        // on the dashboard, on by default; turn it off where Copilot does not review every push, or no PR gets past this.
        if (requireCopilotReview && !Nodes(pr, "reviews").Any(r => Login(r) == CopilotLogin
                && r.TryGetProperty("commit", out var c) && c.ValueKind == JsonValueKind.Object && Text(c, "oid") == head))
            return No("Copilot has not reviewed this commit");

        var threads = pr.GetProperty("reviewThreads");
        if (threads.GetProperty("totalCount").GetInt32() > 100 || Nodes(pr, "reviewThreads").Any(t => !t.GetProperty("isResolved").GetBoolean()))
            return No("it has unresolved review threads");

        var commit = Nodes(pr, "commits").Select(n => n.GetProperty("commit")).FirstOrDefault();
        if (commit.ValueKind != JsonValueKind.Object || Text(commit, "oid") != head
            || commit.GetProperty("statusCheckRollup") is not { ValueKind: JsonValueKind.Object } rollup)
            return No("it has no checks");
        var contexts = rollup.GetProperty("contexts");
        var checks = Nodes(rollup, "contexts").Select(c => Text(c, "state") ?? (Text(c, "status") == "COMPLETED" ? Text(c, "conclusion") : null)).ToList();
        if (contexts.GetProperty("totalCount").GetInt32() != checks.Count) return No("it has too many checks to read");
        if (checks.Any(c => c is not ("SUCCESS" or "NEUTRAL" or "SKIPPED")) || !checks.Contains("SUCCESS"))
            return No("its checks are not all green");
        return (null, head);
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement e, string name) => e.GetProperty(name).GetProperty("nodes").EnumerateArray();

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Login(JsonElement e) =>
        e.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object ? Text(a, "login") : null;
}
