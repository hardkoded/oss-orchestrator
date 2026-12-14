using System.Text.Json;

namespace OssOrchestrator.Agent;

/// <summary>What the help desk needs from GitHub, the sessions and the machine.</summary>
public interface IHelpHost
{
    Task<JsonDocument> CommentsAsync(RepoDoc repo, int issue);
    Task PostCommentAsync(RepoDoc repo, int issue, string body);
    /// <summary>False when the requester could not be told; it is tried again on the next pass.</summary>
    Task<bool> TellAsync(SessionInfo session, string text);
    Task RemoveLabelAsync(RepoDoc repo, int issue);
    /// <summary>The branch of the issue in the repo itself, or null. A fork's branch never counts.</summary>
    Task<string?> BranchAsync(RepoDoc repo, int issue, int? pr);
    Task<string> RunAsync(HelpKind kind, RepoDoc repo, string branch);
    /// <summary>Wakes the agent, so a finished run is answered at once.</summary>
    void Wake();
    Task LogAsync(string line);
}

/// <summary>
/// The requests of cloud workers for local help. Each pass moves them one step on. One helper runs at a time, in the
/// background. All the state that must survive a restart is on the session (<see cref="CloudDoc.Help"/>).
/// </summary>
public sealed class HelpDesk(IHelpHost host)
{
    private static readonly TimeSpan RetryTellAfter = TimeSpan.FromMinutes(30);

    private readonly Dictionary<string, DateTimeOffset> tellFailed = [];
    private (string Key, DateTimeOffset RequestedAt, Task<string> Task)? running;

    /// <summary>The session status the dashboard shows for a request, or null when it does not change it.</summary>
    public static string? StatusFor(HelpDoc? help) => help?.State switch
    {
        "asking" => "help-asking",
        "queued" or "running" => "helping",
        _ => null,
    };

    /// <summary>The user's answer to a request on the dashboard.</summary>
    public static string Decide(ConfigDoc config, CommandDoc cmd, bool approve)
    {
        var help = config.Repos.FirstOrDefault(r => r.Repo == cmd.Repo)?.Cloud.GetValueOrDefault($"{cmd.Issue}")?.Help;
        if (help is not { State: "asking" }) return $"could not answer: {cmd.Repo} #{cmd.Issue} has no help request that waits";
        if (approve) help.State = "queued";
        else Answer(help, "The user declined this request. Go on without it, or ask the user.");
        return $"{(approve ? "approved" : "declined")} the help request of {cmd.Repo} #{cmd.Issue}";
    }

    /// <summary>
    /// <paramref name="labelled"/> holds the "repo#issue" with the needs-local label. True when a session changed and
    /// the config must be saved.
    /// </summary>
    public async Task<bool> PassAsync(ConfigDoc config, IReadOnlyList<SessionInfo> shown, IReadOnlySet<string> labelled,
        IReadOnlyDictionary<string, HelpKind> kinds, ISet<string> own, Func<SessionInfo, int?> prOf)
    {
        // A finished run that no session waits for any more is forgotten, so the next one can start. The config says so,
        // not the shown sessions: a session is missing there when GitHub could not be read.
        if (running is { Task.IsCompleted: true } over && !config.Repos.Any(r => r.Cloud.Any(c =>
                $"{r.Repo}#{c.Key}" == over.Key && c.Value is { Local: false, Help.State: "running" } && c.Value.Help.RequestedAt == over.RequestedAt)))
            running = null;
        var changed = false;
        foreach (var session in shown)
        {
            var repo = config.Repos.FirstOrDefault(r => r.Repo == session.Repo);
            if (repo?.Cloud.GetValueOrDefault($"{session.Issue}") is not { Local: false } doc) continue;
            var key = $"{session.Repo}#{session.Issue}";
            try { changed |= await StepAsync(repo, session, doc, key, labelled.Contains(key), kinds, own, prOf); }
            catch (Exception e)
            {
                // What the step did before it failed is kept, so a finished report is not lost and no comment is posted twice.
                changed = true;
                await host.LogAsync($"could not handle the help request of {key}: {e.Message}");
            }
        }
        return changed;
    }

    private async Task<bool> StepAsync(RepoDoc repo, SessionInfo session, CloudDoc doc, string key, bool isLabelled,
        IReadOnlyDictionary<string, HelpKind> kinds, ISet<string> own, Func<SessionInfo, int?> prOf)
    {
        var changed = false;
        if (isLabelled && doc.Help is null or { State: "done" })
        {
            using var comments = await host.CommentsAsync(repo, session.Issue);
            // A request from before this session started belongs to an earlier one.
            if (HelpRequest.Newest(comments.RootElement, own) is not { } request || request.At < doc.CreatedAt) return false;
            if (doc.Help is { } last && request.At <= last.RequestedAt)
            {
                // Answered already; only the label was left behind.
                await host.RemoveLabelAsync(repo, session.Issue);
                return false;
            }
            doc.Help = new HelpDoc { Name = request.Name, RequestedAt = request.At, State = "asking" };
            changed = true;
            if (!kinds.TryGetValue(request.Name, out var asked) || asked.Repo != repo.Repo)
                Answer(doc.Help, $"There is no help of the kind `{request.Name}` for this repo.");
            else if (!asked.Approve)
                doc.Help.State = "queued";
            await host.LogAsync($"{key} asked for local help: {request.Name}");
        }
        if (doc.Help is not { } help) return changed;

        if (help.State == "running")
        {
            if (running is not { } run || run.Key != key || run.RequestedAt != help.RequestedAt)
            {
                // The agent restarted during the run. The user decides again.
                help.State = "asking";
                return true;
            }
            if (!run.Task.IsCompleted) return changed;
            running = null;
            Answer(help, run.Task.IsCompletedSuccessfully ? run.Task.Result : $"The helper failed: {run.Task.Exception?.GetBaseException().Message}");
            changed = true;
        }

        if (help.State == "queued" && running is null)
        {
            if (!kinds.TryGetValue(help.Name, out var kind) || kind.Repo != repo.Repo)
                Answer(help, $"There is no help of the kind `{help.Name}` for this repo any more.");
            else if (await host.BranchAsync(repo, session.Issue, prOf(session)) is not { } branch)
                Answer(help, $"There is no branch for this issue on origin. Push fix/{session.Issue} or open the PR, then ask again.");
            else
            {
                var task = host.RunAsync(kind, repo, branch);
                _ = task.ContinueWith(_ => host.Wake(), TaskScheduler.Default);
                running = (key, help.RequestedAt, task);
                help.State = "running";
                await host.LogAsync($"{key}: started local help {help.Name} on {branch}");
            }
            changed = true;
        }

        if (help.State == "answering")
        {
            await host.PostCommentAsync(repo, session.Issue, help.Reply!);
            help.State = "posted";
            changed = true;
        }
        if (help.State == "posted" && !(tellFailed.TryGetValue(key, out var failed) && DateTimeOffset.UtcNow - failed < RetryTellAfter))
        {
            bool told;
            try { told = await host.TellAsync(session, HelpRequest.Ping(repo.Repo, session.Issue, help.Name)); }
            catch (CloudSessionGoneException)
            {
                // The reply is on the issue. An unreachable session is tried again later, not on every pass.
                tellFailed[key] = DateTimeOffset.UtcNow;
                throw;
            }
            if (!told) return changed;
            tellFailed.Remove(key);
            help.State = "done";
            changed = true;
            // A request posted while this one was open keeps the label, so the next pass reads it.
            using var comments = await host.CommentsAsync(repo, session.Issue);
            if (HelpRequest.Newest(comments.RootElement, own) is not { } newer || newer.At <= help.RequestedAt)
                await host.RemoveLabelAsync(repo, session.Issue);
        }
        return changed;
    }

    private static void Answer(HelpDoc help, string report)
    {
        help.Reply = HelpRequest.ReplyComment(help.Name, report);
        help.State = "answering";
    }
}
