using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public sealed class NudgeDocTests
{
    private static NudgeDoc Remembering(params string[] keys) =>
        new() { Comments = keys.ToDictionary(k => k, _ => DateTimeOffset.UnixEpoch) };

    [Fact]
    public void A_session_that_is_no_longer_listed_is_forgotten()
    {
        var doc = Remembering("o/a#1", "o/a#2");
        doc.ForgetComments(new HashSet<string> { "o/a#1" }, []);
        Assert.Equal(["o/a#1"], doc.Comments.Keys);
    }

    [Fact]
    public void A_repo_whose_issue_list_was_not_read_keeps_its_memory()
    {
        var doc = Remembering("o/a#1", "o/a-net#2");
        doc.ForgetComments(new HashSet<string>(), ["o/a"]);
        Assert.Equal(["o/a#1"], doc.Comments.Keys);
    }
}
