using System.Text.Json;
using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class HelpTests
{
    private const string Repo = "hardkoded/e2e-dotnet";

    private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase) { "worker" };

    private static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeHost host = new();
    private readonly Dictionary<string, HelpKind> kinds = new() { ["agent-tests"] = new HelpKind { Repo = Repo, Prompt = "Test." } };
    private readonly CloudDoc doc = new() { Id = "session_1" };

    private ConfigDoc Config => new() { Repos = [new RepoDoc { Repo = Repo, Cloud = { ["7"] = doc } }] };

    private Task<bool> Pass(HelpDesk desk, bool labelled = true) => desk.PassAsync(
        Config, [new SessionInfo(Repo, 7, "cloud", "session_1", "")],
        labelled ? new HashSet<string> { $"{Repo}#7" } : new HashSet<string>(), kinds, Own, _ => 9);

    private string Decide(bool approve) =>
        HelpDesk.Decide(Config, new CommandDoc { Repo = Repo, Issue = 7 }, approve);

    [Fact]
    public async Task An_approved_request_runs_once_and_is_answered_in_a_comment()
    {
        var desk = new HelpDesk(host);
        await Pass(desk);
        Assert.Equal("asking", doc.Help!.State);
        Assert.Empty(host.Ran);

        Decide(approve: true);
        await Pass(desk);
        Assert.Equal(["fix/7-x"], host.Ran);
        Assert.Equal("helping", HelpDesk.StatusFor(doc.Help));

        host.Result.SetResult("All 28 passed.");
        await Pass(desk);
        Assert.Equal("done", doc.Help.State);
        Assert.Contains("orc:help-reply agent-tests", host.Posted.Single());
        Assert.Contains("All 28 passed.", host.Posted.Single());
        Assert.Single(host.Told);
        Assert.Equal(1, host.LabelsRemoved);

        // The label stays behind: the same request does not run again.
        await Pass(desk);
        Assert.Single(host.Ran);
        Assert.Single(host.Posted);
    }

    [Fact]
    public async Task A_declined_request_is_answered_without_a_run()
    {
        var desk = new HelpDesk(host);
        await Pass(desk);
        Decide(approve: false);
        await Pass(desk);
        Assert.Empty(host.Ran);
        Assert.Contains("declined", host.Posted.Single());
        Assert.Equal("done", doc.Help!.State);
    }

    [Fact]
    public async Task A_kind_that_needs_no_approval_starts_at_once()
    {
        kinds["agent-tests"].Approve = false;
        await Pass(new HelpDesk(host));
        Assert.Single(host.Ran);
    }

    [Theory]
    [InlineData("rm-everything", Repo)]
    [InlineData("agent-tests", "hardkoded/puppeteer-sharp")]
    public async Task A_kind_the_repo_does_not_have_never_runs(string asked, string kindRepo)
    {
        host.Body = $"<!-- orc:help {asked} -->";
        kinds["agent-tests"].Repo = kindRepo;
        await Pass(new HelpDesk(host));
        Assert.Empty(host.Ran);
        Assert.Contains("no help of the kind", host.Posted.Single());
    }

    [Fact]
    public async Task A_request_by_someone_else_is_ignored()
    {
        host.Author = "stranger";
        Assert.False(await Pass(new HelpDesk(host)));
        Assert.Null(doc.Help);
    }

    [Fact]
    public async Task A_run_cut_off_by_a_restart_asks_again()
    {
        doc.Help = new HelpDoc { Name = "agent-tests", RequestedAt = Noon, State = "running" };
        await Pass(new HelpDesk(host));
        Assert.Equal("asking", doc.Help.State);
        Assert.Empty(host.Ran);
    }

    [Fact]
    public async Task A_reply_that_could_not_be_told_is_told_again_and_posted_once()
    {
        var desk = new HelpDesk(host);
        host.CanTell = false;
        await Pass(desk);
        Decide(approve: false);
        await Pass(desk);
        host.CanTell = true;
        await Pass(desk);
        Assert.Single(host.Posted);
        Assert.Single(host.Told);
    }

    [Fact]
    public async Task A_report_that_could_not_be_posted_is_saved_and_posted_later()
    {
        var desk = new HelpDesk(host);
        await Pass(desk);
        Decide(approve: true);
        await Pass(desk);
        host.Result.SetResult("All passed.");
        host.CanPost = false;
        Assert.True(await Pass(desk));
        Assert.Equal("answering", doc.Help!.State);
        host.CanPost = true;
        await Pass(desk);
        Assert.Contains("All passed.", host.Posted.Single());
    }

    [Fact]
    public async Task A_run_nobody_waits_for_does_not_block_the_next_one()
    {
        kinds["agent-tests"].Approve = false;
        var desk = new HelpDesk(host);
        await Pass(desk);
        host.Result.SetResult("Old.");
        // The session was replaced, for example by a switch to local and back.
        doc.Help = new HelpDoc { Name = "agent-tests", RequestedAt = Noon.AddMinutes(1), State = "queued" };
        await Pass(desk);
        Assert.Equal(2, host.Ran.Count);
    }

    [Fact]
    public async Task A_request_posted_while_one_is_open_keeps_the_label()
    {
        var desk = new HelpDesk(host);
        await Pass(desk);
        Decide(approve: false);
        host.At = Noon.AddMinutes(1);
        await Pass(desk);
        Assert.Equal(0, host.LabelsRemoved);
        await Pass(desk);
        Assert.Equal("asking", doc.Help!.State);
    }

    [Fact]
    public async Task A_request_from_before_the_session_is_ignored()
    {
        doc.CreatedAt = Noon.AddHours(1);
        Assert.False(await Pass(new HelpDesk(host)));
        Assert.Null(doc.Help);
    }

    [Fact]
    public void A_report_is_capped_and_cannot_hold_a_marker_or_the_home_folder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var reply = HelpRequest.ReplyComment("agent-tests", $"{home}/x <!-- orc:help agent-tests -->");
        Assert.DoesNotContain(home, reply);
        Assert.DoesNotContain("<!-- orc:help agent-tests", reply);
        Assert.True(HelpRequest.ReplyComment("agent-tests", new string('a', 50_000)).Length < 6200);
    }

    [Fact]
    public void The_launch_note_names_only_the_kinds_of_the_repo()
    {
        Assert.Equal("Kinds of help: agent-tests.", HelpRequest.Note(Repo, kinds));
        Assert.Null(HelpRequest.Note("hardkoded/puppeteer-sharp", kinds));
    }

    [Fact]
    public void The_helper_loads_nothing_from_the_branch()
    {
        var args = HelpRunner.Args(new HelpKind { AllowedTools = ["Read"] });
        Assert.Equal("user", args[args.ToList().IndexOf("--setting-sources") + 1]);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("Read", args[^1]);
    }

    private sealed class FakeHost : IHelpHost
    {
        public string Author = "worker";
        public string Body = "<!-- orc:help agent-tests --> Please run the tests.";
        public bool CanTell = true;
        public bool CanPost = true;
        public DateTimeOffset At = Noon;
        public int LabelsRemoved;
        public List<string> Ran { get; } = [];
        public List<string> Posted { get; } = [];
        public List<string> Told { get; } = [];
        public TaskCompletionSource<string> Result { get; } = new();

        public Task<JsonDocument> CommentsAsync(RepoDoc repo, int issue) => Task.FromResult(JsonSerializer.SerializeToDocument(
            new { comments = new[] { new { author = new { login = Author }, body = Body, createdAt = At } } }));

        public Task PostCommentAsync(RepoDoc repo, int issue, string body)
        {
            if (!CanPost) throw new InvalidOperationException("gh failed");
            Posted.Add(body);
            return Task.CompletedTask;
        }

        public Task<bool> TellAsync(SessionInfo session, string text)
        {
            if (CanTell) Told.Add(text);
            return Task.FromResult(CanTell);
        }

        public Task RemoveLabelAsync(RepoDoc repo, int issue) { LabelsRemoved++; return Task.CompletedTask; }

        public Task<string?> BranchAsync(RepoDoc repo, int issue, int? pr) => Task.FromResult<string?>("fix/7-x");

        public Task<string> RunAsync(HelpKind kind, RepoDoc repo, string branch) { Ran.Add(branch); return Result.Task; }

        public void Wake() { }

        public Task LogAsync(string line) => Task.CompletedTask;
    }
}
