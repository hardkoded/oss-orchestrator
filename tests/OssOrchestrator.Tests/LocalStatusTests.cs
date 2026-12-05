using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

/// <summary>Runs the status tools against a fake gh on the PATH, which records each call.</summary>
public sealed class LocalStatusTests : IDisposable
{
    private sealed class MemoryStore(ConfigDoc config) : IConfigStore
    {
        public Task<ConfigDoc> LoadConfigAsync(string panelReposPath) => Task.FromResult(config);
        public Task SaveConfigAsync(ConfigDoc doc) => Task.CompletedTask;
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("orc-gh").FullName;
    private readonly string? _path = Environment.GetEnvironmentVariable("PATH");
    private readonly CloudDoc _session = new() { Local = true };
    private readonly OrcTools _tools;

    public LocalStatusTests()
    {
        var gh = Path.Combine(_dir, "gh");
        File.WriteAllText(gh, $$"""
            #!/bin/sh
            echo "$*" | tr '\n' ' ' >> "{{_dir}}/calls"
            echo >> "{{_dir}}/calls"
            if [ "$2" = view ]; then echo '{"labels":[{"name":"needs-answer"},{"name":"waiting-on"}]}'; fi
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("PATH", $"{_dir}{Path.PathSeparator}{_path}");
        var repo = new RepoDoc { Repo = "o/a", Folder = "/nowhere/a", Cloud = { ["7"] = _session } };
        _tools = new OrcTools(new OrcContext(new MemoryStore(new ConfigDoc { Repos = [repo] }), "", false, TextWriter.Null));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _path);
        Directory.Delete(_dir, true);
    }

    private string[] Calls => File.ReadAllLines(Path.Combine(_dir, "calls")).Select(l => l.Trim()).ToArray();

    [Fact]
    public async Task A_question_is_saved_and_labelled_and_working_clears_it()
    {
        await _tools.ReportNeedsAnswerAsync("o/a", 7, "Which one?", ["A", "B"], "A");

        Assert.Equal("Which one?\n1. A\n2. B\nRecommended: A", _session.Question);
        Assert.Contains("issue edit 7 --add-label needs-answer", Calls);

        await _tools.UpdateIssueStatusAsync("o/a", 7, LocalStatus.working);

        Assert.Null(_session.Question);
        Assert.Contains("issue edit 7 --remove-label needs-answer", Calls);
        Assert.Contains("issue edit 7 --remove-label waiting-on", Calls);
    }

    [Fact]
    public async Task Blocked_names_the_blockers_and_keeps_the_waiting_label()
    {
        await _tools.UpdateIssueStatusAsync("o/a", 7, LocalStatus.blocked, [3, 4]);

        Assert.Contains(Calls, c => c.StartsWith("issue comment 7") && c.Contains("<!-- orc:blocked-by #3 -->") && c.Contains("<!-- orc:blocked-by #4 -->"));
        Assert.Contains("issue edit 7 --add-label waiting-on", Calls);
        Assert.Contains("issue edit 7 --remove-label needs-answer", Calls);
        Assert.DoesNotContain("issue edit 7 --remove-label waiting-on", Calls);
    }
}
