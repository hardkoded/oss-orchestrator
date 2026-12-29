using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;
using OssOrchestrator.Web.Data;

namespace OssOrchestrator.Web.Pages;

public sealed class IndexModel(OrcDb db, IMemoryCache cache) : PageModel
{
    public StateDoc? State { get; private set; }
    public ConfigDoc? Config { get; private set; }
    public List<CommandDoc> Recent { get; private set; } = [];
    public List<CommandDoc> Pending { get; private set; } = [];
    public SessionBoard Board { get; private set; } = SessionGroups.Build([], []);
    public List<HistoryPoint> History { get; private set; } = [];
    public string? HistoryError { get; private set; }
    /// <summary>The local agents the orchestrator runs itself (Agents tab), with what they are working on.</summary>
    public List<AgentProfileDoc> Profiles { get; private set; } = [];
    public string? ProfilesError { get; private set; }
    public string? Error { get; private set; }
    public string? Message { get; private set; }

    public bool StateIsStale => State is null || DateTimeOffset.UtcNow - State.At > TimeSpan.FromMinutes(10);

    /// <summary>True while one of these commands waits for the agent. A null repo or issue matches any.</summary>
    public bool IsPending(string? repo, int? issue, params string[] types) =>
        Pending.Any(c => types.Contains(c.Type) && (repo is null || c.Repo == repo) && (issue is null || c.Issue == issue));

    public async Task OnGetAsync()
    {
        Message = TempData["Message"] as string;
        try
        {
            State = await db.ReadStateAsync();
            Config = await db.ReadConfigAsync();
            Recent = await db.RecentCommandsAsync();
            Pending = await db.PendingCommandsAsync(State?.At ?? DateTimeOffset.MinValue);
            Board = SessionGroups.Build(State?.Sessions ?? [], State?.Issues ?? []);
        }
        catch (Exception e)
        {
            Error = $"Could not read the database: {e.Message}";
            // The script keeps what is on screen when a refresh does not succeed.
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
        // Apart from the rest, so a history failure leaves the dashboard working. The page reloads every 15 seconds,
        // and the history changes slowly, so it is read every 5 minutes. A failed read is not kept.
        try
        {
            History = await cache.GetOrCreateAsync("history", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                var now = DateTimeOffset.UtcNow;
                return HistoryChart.Points(await db.HistoryAsync(now.AddDays(-HistoryChart.Days)), now);
            }) ?? [];
        }
        catch (Exception e)
        {
            HistoryError = $"Could not read the history: {e.Message}";
        }
        // Apart from the rest too, so a profiles failure leaves the dashboard working.
        try { Profiles = await db.AgentProfilesAsync(); }
        catch (Exception e) { ProfilesError = $"Could not read the local agents: {e.Message}"; }
    }

    public async Task<IActionResult> OnPostCommandAsync(string? cmd)
    {
        try
        {
            var (commands, error) = CommandFactory.FromButton(cmd, await db.ReadConfigAsync(), User.Identity?.Name);
            foreach (var command in commands) await db.QueueAsync(command);
            TempData["Message"] = error
                ?? (commands.Count == 0 ? "Nothing to change." : $"Sent: {string.Join(", ", commands.Select(Activity.Describe))}.");
        }
        catch (Exception e)
        {
            TempData["Message"] = $"Could not send the command: {e.Message}";
        }
        return RedirectToPage();
    }

    /// <summary>Sends one free-text message to a session. The agent delivers it (cloud directly, managed over ACP, other local sessions by queue).</summary>
    public async Task<IActionResult> OnPostMessageAsync(string? repo, int? issue, string? text)
    {
        try
        {
            var (command, error) = CommandFactory.Build("message", repo, issue, text, User.Identity?.Name);
            if (command is null) TempData["Message"] = error;
            else
            {
                await db.QueueAsync(command);
                TempData["Message"] = $"Sent: {Activity.Describe(command)}.";
            }
        }
        catch (Exception e)
        {
            TempData["Message"] = $"Could not send the message: {e.Message}";
        }
        return RedirectToPage();
    }

    /// <summary>Sets the texts that move a local session to the cloud when its last message contains one. One per line.</summary>
    public async Task<IActionResult> OnPostSwitchTextsAsync(string? texts)
    {
        try
        {
            var (command, error) = CommandFactory.Build("switch_texts", null, null, texts, User.Identity?.Name);
            if (command is null) TempData["Message"] = error;
            else
            {
                await db.QueueAsync(command);
                TempData["Message"] = $"Sent: {Activity.Describe(command)}.";
            }
        }
        catch (Exception e)
        {
            TempData["Message"] = $"Could not save the texts: {e.Message}";
        }
        return RedirectToPage();
    }

    /// <summary>Sets when the user sleeps: whether it is on, the days that are all sleep, and the night hours of the other days.</summary>
    public async Task<IActionResult> OnPostSleepAsync(bool? enabled, int[]? days, int? start, int? end)
    {
        try
        {
            if (start is not (>= 0 and <= 23) || end is not (>= 0 and <= 23))
            {
                TempData["Message"] = "The sleeping hours must be between 0 and 23.";
                return RedirectToPage();
            }
            var value = $"{(enabled ?? false).ToString().ToLowerInvariant()}|{string.Join(',', days ?? [])}|{start}|{end}";
            var (command, error) = CommandFactory.Build("sleep_schedule", null, null, value, User.Identity?.Name);
            if (command is null) TempData["Message"] = error;
            else
            {
                await db.QueueAsync(command);
                TempData["Message"] = $"Sent: {Activity.Describe(command)}.";
            }
        }
        catch (Exception e)
        {
            TempData["Message"] = $"Could not save the sleeping schedule: {e.Message}";
        }
        return RedirectToPage();
    }

    /// <summary>Creates, edits or deletes one local agent profile. Profiles live in the database; the agent reads them each pass.</summary>
    public async Task<IActionResult> OnPostAgentAsync(string? id, string? name, string? pwd, string? model, string? provider,
        string? effort, string? permission, string? repo, bool? enabled, string? delete, string? host, string? repofolder, int? maxlive,
        string? herdrspace, string? agent)
    {
        try
        {
            if (delete == "1")
            {
                if (!string.IsNullOrEmpty(id)) await db.DeleteAgentProfileAsync(id);
                TempData["Message"] = "Deleted the local agent. A session it started keeps its worktree and ends on its own.";
                return RedirectToPage();
            }
            var profile = new AgentProfileDoc
            {
                Id = string.IsNullOrEmpty(id) ? $"agent-{Guid.NewGuid():N}" : id,
                Name = name ?? "",
                Pwd = pwd ?? "",
                Agent = agent,
                Model = model,
                Provider = provider,
                Effort = effort,
                PermissionMode = permission ?? "",
                Repo = repo ?? "",
                Host = host ?? "",
                RepoFolder = repofolder ?? "",
                Enabled = enabled ?? false,
                MaxLiveSessions = maxlive ?? 1,
                HerdrSpace = herdrspace,
            };
            TempData["Message"] = AgentProfileDoc.Validate(profile) is { } error
                ? error
                : await SaveAsync(profile);
        }
        catch (Exception e)
        {
            TempData["Message"] = $"Could not save the local agent: {e.Message}";
        }
        return RedirectToPage();

        async Task<string> SaveAsync(AgentProfileDoc saved)
        {
            await db.PutAgentProfileAsync(saved);
            return $"{(saved.Enabled ? "Saved" : "Saved (off)")}: {saved.Name} runs up to {saved.MaxLiveSessions} live {(saved.MaxLiveSessions == 1 ? "session" : "sessions")} with {(saved.Agent ?? "fx")} claiming {saved.Repo} in worktrees under {saved.Pwd}" +
                (string.IsNullOrWhiteSpace(saved.Host) ? "." : $" on {saved.Host} (repo folder {saved.RepoFolder}).");
        }
    }
}
