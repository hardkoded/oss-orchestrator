using System.Net;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class LocalAgentTests
{
    private sealed class MemoryStore(ConfigDoc config) : IConfigStore
    {
        public int Saves { get; private set; }
        public Task<ConfigDoc> LoadConfigAsync(string panelReposPath) => Task.FromResult(config);
        public Task SaveConfigAsync(ConfigDoc doc) { Saves++; return Task.CompletedTask; }
    }

    private static RepoDoc Repo() => new() { Repo = "o/a", Folder = "/nowhere/a" };

    private static OrcContext Context(RepoDoc repo, bool dryRun = false) =>
        new(new MemoryStore(new ConfigDoc { Repos = [repo] }), "", dryRun, TextWriter.Null);

    private static IssueInfo[] Issues =>
    [
        new(1, "assigned", true), new(2, "taken", false, InProgress: true), new(3, "parked", false, Blocked: true),
        new(4, "ignored", false), new(5, "tracked", false), new(6, "free", false), new(7, "first", false, TopPriority: true),
    ];

    [Theory]
    [InlineData(null, 7)]
    [InlineData(6, 6)]
    [InlineData(1, null)]
    [InlineData(4, null)]
    [InlineData(5, null)]
    [InlineData(99, null)]
    public void A_claim_gets_only_a_free_issue(int? asked, int? expected)
    {
        var repo = Repo();
        repo.Ignored.Add(4);
        repo.Cloud["5"] = new CloudDoc();

        Assert.Equal(expected, LocalWork.Pick(repo, Issues, asked, 0));
    }

    [Fact]
    public void A_paused_repo_gives_nothing()
    {
        var repo = Repo();
        repo.Paused = true;

        Assert.Null(LocalWork.Pick(repo, Issues, null, 0));
    }

    [Fact]
    public void The_prompt_names_the_issue_and_leaves_no_placeholder()
    {
        var prompt = LocalWork.Prompt(Repo(), 12);

        Assert.Contains("#12 of o/a", prompt);
        Assert.Contains("/nowhere/a", prompt);
        Assert.DoesNotContain("{{", prompt);
        Assert.Contains("until the PR is merged or closed", prompt);
    }

    [Fact]
    public async Task Messages_are_read_once()
    {
        var repo = Repo();
        repo.Cloud["7"] = new CloudDoc { Local = true, Messages = ["The build is red."] };
        var tools = new OrcTools(Context(repo));

        Assert.Equal("The build is red.", await tools.GetMessagesAsync("o/a", 7));
        Assert.Equal("No new messages.", await tools.GetMessagesAsync("o/a", 7));
    }

    [Theory]
    [InlineData(8)]   // a cloud session
    [InlineData(9)]   // the session ended
    public async Task Messages_of_no_local_session_are_not_an_error(int issue)
    {
        var repo = Repo();
        repo.Cloud["8"] = new CloudDoc { Messages = ["Not yours."] };
        var tools = new OrcTools(Context(repo));

        Assert.Contains("stop calling get_messages", await tools.GetMessagesAsync("o/a", issue));
    }

    [Theory]
    [InlineData("o/other", 7, false)]
    [InlineData("o/a", 8, false)]   // a cloud session
    [InlineData("o/a", 9, false)]   // no session
    [InlineData("o/a", 7, true)]    // dry run
    public async Task A_tool_refuses_what_is_not_its_own(string name, int issue, bool dryRun)
    {
        var repo = Repo();
        repo.Cloud["7"] = new CloudDoc { Local = true };
        repo.Cloud["8"] = new CloudDoc();
        var tools = new OrcTools(Context(repo, dryRun));

        await Assert.ThrowsAsync<McpException>(() => tools.ReportNeedsAnswerAsync(name, issue, "Which one?", ["a"]));
    }

    [Fact]
    public async Task The_server_lists_the_tools_and_rejects_web_pages()
    {
        await using var app = await McpServer.StartAsync("http://127.0.0.1:0/mcp", Context(Repo()));
        var url = new Uri(app.Urls.Single() + "/mcp");
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions { Endpoint = url }));

        var tools = await client.ListToolsAsync();

        Assert.Equal(["claim_issue", "get_messages", "report_needs_answer", "update_issue_status"], tools.Select(t => t.Name).Order());
        using var http = new HttpClient();
        using var rebound = new HttpRequestMessage(HttpMethod.Post, url) { Headers = { Host = "evil.example" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(rebound)).StatusCode);
        using var page = new HttpRequestMessage(HttpMethod.Post, url) { Headers = { { "Origin", "https://evil.example" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(page)).StatusCode);
    }

    [Fact]
    public async Task The_server_listens_on_loopback_only() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => McpServer.StartAsync("http://0.0.0.0:5391/mcp", Context(Repo())));
}
