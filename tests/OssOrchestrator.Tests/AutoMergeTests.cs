using System.Text.Json;
using System.Text.Json.Nodes;
using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class AutoMergeTests
{
    private const string Head = "0123456789012345678901234567890123456789";

    private static JsonNode Ready() => JsonNode.Parse("""
        {"data":{"viewer":{"login":"me"},"repository":{"defaultBranchRef":{"name":"main"},"pullRequest":{
          "isDraft":false,"isCrossRepository":false,"mergeable":"MERGEABLE","reviewDecision":null,"baseRefName":"main",
          "headRefOid":"HEAD","author":{"login":"me"},"labels":{"nodes":[{"name":"ready-to-merge"}]},
          "comments":{"nodes":[{"body":"<!-- orc:ready-to-merge HEAD -->","createdAt":"2026-01-02T00:00:00Z","author":{"login":"me","__typename":"User"}}]},
          "reviews":{"nodes":[{"submittedAt":"2026-01-03T00:00:00Z","author":{"login":"coderabbitai","__typename":"Bot"}}]},
          "reviewThreads":{"totalCount":1,"nodes":[{"isResolved":true}]},
          "commits":{"nodes":[{"commit":{"oid":"HEAD","statusCheckRollup":{"contexts":{"totalCount":2,
            "nodes":[{"status":"COMPLETED","conclusion":"SUCCESS"},{"state":"SUCCESS"}]}}}}]}
        }}}}
        """.Replace("HEAD", Head))!;

    private static string? Reason(Action<JsonNode> change)
    {
        var answer = Ready();
        change(answer["data"]!["repository"]!["pullRequest"]!);
        return AutoMerge.Refusal(JsonSerializer.SerializeToElement(answer)).Reason;
    }

    [Fact]
    public void A_marked_green_pr_is_merged_at_its_head()
    {
        Assert.Equal((null, Head), AutoMerge.Refusal(JsonSerializer.SerializeToElement(Ready())));
    }

    [Theory]
    [InlineData("isDraft", "true")]
    [InlineData("isCrossRepository", "true")]
    [InlineData("mergeable", "\"CONFLICTING\"")]
    [InlineData("mergeable", "\"UNKNOWN\"")]
    [InlineData("reviewDecision", "\"CHANGES_REQUESTED\"")]
    [InlineData("baseRefName", "\"release\"")]
    [InlineData("author", "{\"login\":\"other\"}")]
    [InlineData("labels", "{\"nodes\":[]}")]
    [InlineData("headRefOid", "\"ffffffffffffffffffffffffffffffffffffffff\"")]
    [InlineData("reviewThreads", "{\"totalCount\":1,\"nodes\":[{\"isResolved\":false}]}")]
    [InlineData("comments", "{\"nodes\":[]}")]
    public void Anything_off_keeps_the_pr_open(string field, string value) =>
        Assert.NotNull(Reason(pr => pr[field] = JsonNode.Parse(value)));

    [Theory]
    [InlineData("{\"status\":\"COMPLETED\",\"conclusion\":\"FAILURE\"}")]
    [InlineData("{\"status\":\"IN_PROGRESS\",\"conclusion\":null}")]
    [InlineData("{\"state\":\"PENDING\"}")]
    public void A_check_that_is_not_green_keeps_the_pr_open(string check) =>
        Assert.Equal("its checks are not all green",
            Reason(pr => pr["commits"]!["nodes"]![0]!["commit"]!["statusCheckRollup"]!["contexts"]!["nodes"]![0] = JsonNode.Parse(check)));

    [Theory]
    [InlineData("labels", "{\"nodes\":[]}", true)]
    [InlineData("comments", "{\"nodes\":[]}", true)]
    [InlineData("comments", "{\"nodes\":[{\"body\":\"Looks odd\",\"createdAt\":\"2026-01-04T00:00:00Z\",\"author\":{\"login\":\"other\",\"__typename\":\"User\"}}]}", true)]
    [InlineData("isDraft", "true", false)]
    [InlineData("mergeable", "\"CONFLICTING\"", false)]
    [InlineData("author", "{\"login\":\"other\"}", false)]
    [InlineData("reviewDecision", "\"CHANGES_REQUESTED\"", false)]
    [InlineData("reviewThreads", "{\"totalCount\":1,\"nodes\":[{\"isResolved\":false}]}", false)]
    public void A_merge_the_user_asked_for_needs_no_label_or_marker_but_every_other_check(string field, string value, bool merged)
    {
        var answer = Ready();
        answer["data"]!["repository"]!["pullRequest"]![field] = JsonNode.Parse(value);
        Assert.Equal(merged, AutoMerge.Refusal(JsonSerializer.SerializeToElement(answer), byUser: true).Reason is null);
    }

    [Fact]
    public void Copilot_must_have_reviewed_the_head_when_required()
    {
        var answer = Ready();
        var pr = answer["data"]!["repository"]!["pullRequest"]!;
        Assert.Null(AutoMerge.Refusal(JsonSerializer.SerializeToElement(answer)).Reason);
        Assert.Equal("Copilot has not reviewed this commit", AutoMerge.Refusal(JsonSerializer.SerializeToElement(answer), true).Reason);
        pr["reviews"]!["nodes"]!.AsArray().Add(JsonNode.Parse("""{"submittedAt":"2026-01-03T00:00:00Z","commit":{"oid":"HEAD"},"author":{"login":"copilot-pull-request-reviewer","__typename":"Bot"}}""".Replace("HEAD", Head)));
        Assert.Null(AutoMerge.Refusal(JsonSerializer.SerializeToElement(answer), true).Reason);
        pr["reviews"]!["nodes"]![1]!["commit"]!["oid"] = "ffffffffffffffffffffffffffffffffffffffff";
        Assert.NotNull(AutoMerge.Refusal(JsonSerializer.SerializeToElement(answer), true).Reason);
    }

    [Fact]
    public void A_marker_from_someone_else_does_not_count() =>
        Assert.Equal("no comment says which commit is ready",
            Reason(pr => pr["comments"]!["nodes"]![0]!["author"]!["login"] = "stranger"));

    [Fact]
    public void A_person_writing_after_the_marker_keeps_the_pr_open() =>
        Assert.Equal("a person wrote on it after it was marked ready",
            Reason(pr => pr["reviews"]!["nodes"]![0]!["author"] = JsonNode.Parse("{\"login\":\"someone\",\"__typename\":\"User\"}")));
}
