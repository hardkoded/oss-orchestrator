using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class IssueLabelsTests
{
    [Fact]
    public void Top_priority_counts_from_the_last_time_the_label_was_added()
    {
        var day = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        (string, string, DateTimeOffset)[] history =
        [
            ("labeled", "top-priority", day),
            ("unlabeled", "top-priority", day.AddHours(1)),
            ("labeled", "Top-Priority", day.AddHours(2)),
            ("labeled", "bug", day.AddHours(3)),
        ];

        Assert.Equal(day.AddHours(2), IssueLabels.TopPrioritySince(history));
        Assert.Null(IssueLabels.TopPrioritySince([]));
    }
}
