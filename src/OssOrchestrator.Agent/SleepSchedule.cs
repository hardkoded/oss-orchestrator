namespace OssOrchestrator.Agent;

/// <summary>
/// The hours the user sleeps, kept in the config document. While they are asleep, questions cannot be answered and
/// a PR cannot be reviewed, so the agent parks the issues that wait for an answer and merges the PRs it can.
/// </summary>
public sealed class SleepDoc
{
    /// <summary>Off until the user turns it on: it merges PRs nobody marked ready.</summary>
    public bool Enabled { get; set; }
    /// <summary>Days of the week (0 is Sunday) that count as sleeping from midnight to midnight.</summary>
    public List<int> AllDayDays { get; set; } = [6, 0];
    /// <summary>On the other days, sleeping starts at this hour of the day (0-23) ...</summary>
    public int NightStart { get; set; } = 18;
    /// <summary>... and ends at this hour of the next morning (0-23). Equal hours mean no night.</summary>
    public int NightEnd { get; set; } = 6;
}

public static class SleepSchedule
{
    /// <summary>The label of an issue parked because its question waited while the user slept. The agent removes it, and the blocked label, when the user wakes.</summary>
    public const string IssueLabel = "sleeping-blocked";

    /// <summary>The label of a PR the agent merged while the user slept, until the user dismisses it on the dashboard.</summary>
    public const string MergedLabel = "merged-while-sleeping";

    /// <summary>Whether <paramref name="local"/> (in the agent machine's time zone) falls in the schedule. Pure.</summary>
    public static bool IsSleeping(SleepDoc sleep, DateTime local)
    {
        if (!sleep.Enabled) return false;
        if (sleep.AllDayDays.Contains((int)local.DayOfWeek)) return true;
        var hour = local.Hour;
        return sleep.NightStart > sleep.NightEnd
            ? hour >= sleep.NightStart || hour < sleep.NightEnd
            : hour >= sleep.NightStart && hour < sleep.NightEnd;
    }

    /// <summary>The schedule written as "true|0,6|18|6" (on, all-day days, night start, night end), or an error. Pure.</summary>
    public static (SleepDoc? Sleep, string? Error) Parse(string? value)
    {
        var parts = (value ?? "").Split('|');
        if (parts.Length != 4 || !bool.TryParse(parts[0], out var enabled)) return (null, "the sleeping schedule is not in the form enabled|days|start|end");
        var days = new List<int>();
        foreach (var day in parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(day, out var number) || number is < 0 or > 6) return (null, $"{day} is not a day of the week (0 to 6)");
            if (!days.Contains(number)) days.Add(number);
        }
        if (!int.TryParse(parts[2], out var start) || start is < 0 or > 23 || !int.TryParse(parts[3], out var end) || end is < 0 or > 23)
            return (null, "the sleeping hours must be between 0 and 23");
        return (new SleepDoc { Enabled = enabled, AllDayDays = days, NightStart = start, NightEnd = end }, null);
    }
}
