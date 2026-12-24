namespace OssOrchestrator.Agent;

/// <summary>
/// The texts that make a local session move to the cloud when its last message contains one, such as a worker that
/// reports it ran out of room to reply. The list is one for all agents and is kept in the config document.
/// </summary>
public static class SwitchTexts
{
    public const int MaxTexts = 50;
    public const int MaxLength = 200;
    /// <summary>How much of a managed session's transcript counts as its last message.</summary>
    public const int TranscriptTail = 1500;
    /// <summary>How many lines at the end of a Herdr terminal count as its last message: few, so older output of a resumed worker is not read.</summary>
    public const int TerminalLines = 15;
    /// <summary>How long a failed move waits before it is tried again with the same message.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    /// <summary>What a new config starts with.</summary>
    public static List<string> Defaults() => ["The reply reached the output limit"];

    /// <summary>The texts of a list written one per line: trimmed, without blanks and repeats, cut to the limits. Pure.</summary>
    public static List<string> Parse(string? lines) =>
        (lines ?? "").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Select(l => l.Length > MaxLength ? l[..MaxLength] : l)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxTexts)
            .ToList();

    /// <summary>The first text of the list that the message contains (ignoring case), or null. Pure.</summary>
    public static string? Match(string? message, IEnumerable<string> texts)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        return texts.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && message.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The last lines of a terminal's screen. Pure.</summary>
    public static string LastLines(string screen, int count) =>
        string.Join('\n', screen.Split('\n').Where(l => l.Trim().Length > 0).TakeLast(count));
}
