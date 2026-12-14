using System.Text.Json;

namespace OssOrchestrator.Agent;

/// <summary>The real side effects of the help desk: gh, the session messages and the local helper.</summary>
public sealed class HelpHost(OrcContext orc, TextWriter log, Func<ConfigDoc, SessionInfo, string, Task<bool>> send) : IHelpHost
{
    /// <summary>The config of the current pass, for sending messages.</summary>
    public ConfigDoc Config { get; set; } = new();

    public Task<JsonDocument> CommentsAsync(RepoDoc repo, int issue) => orc.GitHub.IssueCommentsAsync(repo.Folder, issue, CancellationToken.None);

    public Task PostCommentAsync(RepoDoc repo, int issue, string body) => orc.GitHub.CommentAsync(repo.Folder, issue, body, CancellationToken.None);

    public Task<bool> TellAsync(SessionInfo session, string text) => send(Config, session, text);

    public Task RemoveLabelAsync(RepoDoc repo, int issue) => IssueLabels.RemoveNeedsLocalAsync(repo.Folder, issue, CancellationToken.None);

    public Task<string?> BranchAsync(RepoDoc repo, int issue, int? pr) => orc.GitHub.WorkBranchAsync(repo.Folder, issue, pr, CancellationToken.None);

    public Task<string> RunAsync(HelpKind kind, RepoDoc repo, string branch) =>
        Task.Run(() => HelpRunner.RunAsync(kind, RepoPaths.Normalize(repo.Folder), branch, CancellationToken.None));

    public void Wake() => orc.Changed();

    public Task LogAsync(string line) => log.WriteLineAsync($"{DateTime.Now:T} {line}");
}
