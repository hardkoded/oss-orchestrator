using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OssOrchestrator.Agent;

/// <summary>A Telegram message that tells the user a session needs them, so it is sent once and a reply finds its session.</summary>
public sealed class TelegramNote
{
    public long MessageId { get; set; }
    /// <summary>question (the session waits for an answer), help (a help request waits for approval), failing (its PR
    /// stays red or conflicted), ready (its PR waits for the user to merge it) or stuck (it has worked for a long time
    /// without a PR).</summary>
    public string Kind { get; set; } = "";
    /// <summary>Of what was asked, so a new question of the same session is sent again.</summary>
    public string Hash { get; set; } = "";
}

/// <summary>What the Telegram bot remembers across restarts.</summary>
public sealed class TelegramDoc
{
    public string Id { get; set; } = "telegram";
    /// <summary>The next update to read from Telegram.</summary>
    public long Offset { get; set; }
    /// <summary>"repo#issue" -> the message that told the user about it, while the session still needs them.</summary>
    public Dictionary<string, TelegramNote> Sent { get; set; } = [];
    /// <summary>"repo#issue" -> since when its PR is red or conflicted, so one that is not getting fixed is found.</summary>
    public Dictionary<string, DateTimeOffset> Failing { get; set; } = [];
    /// <summary>The Claude conversation the user's own messages continue. Null starts a new one.</summary>
    public string? ChatSession { get; set; }
}

/// <summary>
/// Something the user did in Telegram: a text message (<see cref="About"/> is the message it replies to), or a button
/// press (<see cref="CallbackId"/> is set and <see cref="About"/> is the message the button is on).
/// </summary>
public sealed record TelegramUpdate(long Id, long ChatId, string? Text, long? About, string? CallbackId = null, string? CallbackData = null);

public interface ITelegramApi
{
    /// <summary>Sends a message, with one row of buttons (label, data) when given. Returns the message id.</summary>
    Task<long> SendAsync(long chat, string text, IReadOnlyList<(string Text, string Data)>? buttons, CancellationToken ct);
    /// <summary>Waits up to <paramref name="timeoutSec"/> for updates from <paramref name="offset"/> on.</summary>
    Task<IReadOnlyList<TelegramUpdate>> UpdatesAsync(long offset, int timeoutSec, CancellationToken ct);
    Task AnswerCallbackAsync(string id, string text, CancellationToken ct);
    /// <summary>Shows "typing…" in the chat for a few seconds.</summary>
    Task TypingAsync(long chat, CancellationToken ct);
}

public interface ITelegramStore
{
    Task<TelegramDoc> LoadTelegramAsync();
    Task SaveTelegramAsync(TelegramDoc doc);
    Task QueueCommandAsync(CommandDoc cmd);
}

/// <summary>The Telegram Bot API over HTTPS. Errors never carry the token, which is part of the URL.</summary>
public sealed class TelegramApi(string token) : ITelegramApi
{
    // A long poll waits up to 50 seconds, so the default 100-second timeout fits.
    private readonly HttpClient http = new() { BaseAddress = new Uri($"https://api.telegram.org/bot{token}/") };

    public async Task<long> SendAsync(long chat, string text, IReadOnlyList<(string Text, string Data)>? buttons, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["chat_id"] = chat,
            ["text"] = text,
            ["link_preview_options"] = new JsonObject { ["is_disabled"] = true },
        };
        if (buttons is { Count: > 0 })
            body["reply_markup"] = new JsonObject
            {
                ["inline_keyboard"] = new JsonArray(new JsonArray(buttons
                    .Select(b => (JsonNode)new JsonObject { ["text"] = b.Text, ["callback_data"] = b.Data }).ToArray())),
            };
        using var result = await CallAsync("sendMessage", body, ct);
        return result.RootElement.GetProperty("result").GetProperty("message_id").GetInt64();
    }

    public async Task<IReadOnlyList<TelegramUpdate>> UpdatesAsync(long offset, int timeoutSec, CancellationToken ct)
    {
        using var result = await CallAsync("getUpdates", new JsonObject
        {
            ["offset"] = offset,
            ["timeout"] = timeoutSec,
            ["allowed_updates"] = new JsonArray("message", "callback_query"),
        }, ct);
        var updates = new List<TelegramUpdate>();
        foreach (var u in result.RootElement.GetProperty("result").EnumerateArray())
        {
            var id = u.GetProperty("update_id").GetInt64();
            if (u.TryGetProperty("callback_query", out var pressed))
            {
                // A button on a message too old for Telegram to send along has no chat: chat 0 matches nobody.
                var on = pressed.TryGetProperty("message", out var m) ? m : default;
                updates.Add(new TelegramUpdate(id, ChatOf(on), null, MessageIdOf(on),
                    pressed.GetProperty("id").GetString(), pressed.TryGetProperty("data", out var d) ? d.GetString() : null));
            }
            else if (u.TryGetProperty("message", out var message))
            {
                updates.Add(new TelegramUpdate(id, ChatOf(message), message.TryGetProperty("text", out var t) ? t.GetString() : null,
                    message.TryGetProperty("reply_to_message", out var r) ? MessageIdOf(r) : null));
            }
            else updates.Add(new TelegramUpdate(id, 0, null, null));   // still read, so the offset moves past it
        }
        return updates;

        static long ChatOf(JsonElement message) =>
            message.ValueKind == JsonValueKind.Object && message.TryGetProperty("chat", out var c) ? c.GetProperty("id").GetInt64() : 0;
        static long? MessageIdOf(JsonElement message) =>
            message.ValueKind == JsonValueKind.Object && message.TryGetProperty("message_id", out var i) ? i.GetInt64() : null;
    }

    public async Task AnswerCallbackAsync(string id, string text, CancellationToken ct)
    {
        using var _ = await CallAsync("answerCallbackQuery", new JsonObject { ["callback_query_id"] = id, ["text"] = text }, ct);
    }

    public async Task TypingAsync(long chat, CancellationToken ct)
    {
        using var _ = await CallAsync("sendChatAction", new JsonObject { ["chat_id"] = chat, ["action"] = "typing" }, ct);
    }

    private async Task<JsonDocument> CallAsync(string method, JsonObject body, CancellationToken ct)
    {
        try
        {
            using var response = await http.PostAsJsonAsync(method, body, ct);
            var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean()) return doc;
            var why = doc.RootElement.TryGetProperty("description", out var d) ? d.GetString() : $"HTTP {(int)response.StatusCode}";
            doc.Dispose();
            throw new InvalidOperationException($"Telegram {method} failed: {why}");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException)
        {
            throw new InvalidOperationException($"Telegram {method} failed: {e.Message.Replace(token, "***")}");
        }
    }
}

/// <summary>
/// Tells the user in Telegram what the orchestrator needs from them, and takes the answer there. A session gets one
/// message when it asks a question, when its PR is ready for the user to merge (with a Merge button), when its PR
/// stays red, or when it may be stuck: a reply to that message is sent to the session like a dashboard message, and
/// /park or /release as a reply parks or releases it. A help request that waits for approval gets one message with
/// Approve and Decline buttons. Everything the user does becomes a command in the queue, as if it came from the
/// dashboard. A message that is not a reply goes to the <see cref="ITelegramAssistant"/>, when there is one, and its
/// answer comes back. Only the chat in ORC_TELEGRAM_CHAT_ID is told and listened to.
/// </summary>
public sealed class TelegramBot(ITelegramApi api, long? chat, ITelegramStore store, TextWriter log, ITelegramAssistant? assistant = null)
{
    private const int MaxText = 3900;   // Telegram allows 4096
    private const int MaxAnswer = 4000; // the dashboard's limit for a message to a session
    /// <summary>As on the dashboard (SessionGroups.MayBeStuck in the web project). Keep them in sync.</summary>
    private static readonly TimeSpan StuckAfter = TimeSpan.FromHours(10);
    /// <summary>How long a PR stays red or conflicted before the user is told that its worker is not fixing it.</summary>
    private static readonly TimeSpan FixingAfter = TimeSpan.FromHours(2);

    private readonly SemaphoreSlim gate = new(1, 1);
    // One question to the assistant at a time, in the order they were written.
    private readonly SemaphoreSlim asking = new(1, 1);
    /// <summary>The last question to the assistant, done when its answer was sent.</summary>
    public Task LastAsk { get; private set; } = Task.CompletedTask;
    private TelegramDoc? doc;

    /// <summary>The bot of ORC_TELEGRAM_TOKEN, or null without one. Without ORC_TELEGRAM_CHAT_ID it only tells a chat its id.</summary>
    public static TelegramBot? FromEnvironment(ITelegramStore store, TextWriter log)
    {
        var token = Environment.GetEnvironmentVariable("ORC_TELEGRAM_TOKEN");
        if (string.IsNullOrWhiteSpace(token)) return null;
        long? chat = long.TryParse(Environment.GetEnvironmentVariable("ORC_TELEGRAM_CHAT_ID"), out var id) ? id : null;
        // The assistant starts where the repos are. ORC_TELEGRAM_CLAUDE=off leaves it out.
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folder = Environment.GetEnvironmentVariable("ORC_TELEGRAM_CLAUDE_DIR") is { Length: > 0 } set ? set
            : Directory.Exists(Path.Combine(home, "Code")) ? Path.Combine(home, "Code") : home;
        var more = (Environment.GetEnvironmentVariable("ORC_TELEGRAM_CLAUDE_ALLOW") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var assistant = Environment.GetEnvironmentVariable("ORC_TELEGRAM_CLAUDE") == "off" ? null : new ClaudeAssistant(folder, more);
        return new TelegramBot(new TelegramApi(token.Trim()), chat, store, log, assistant);
    }

    public bool HasChat => chat is not null;

    /// <summary>
    /// What a session needs from the user, the text that says so, and what it is about (a new message is sent when that
    /// changes). Null when it needs nothing. A question comes first, then an approval, then the state of the PR, as
    /// on the dashboard.
    /// </summary>
    public static (string Kind, string Text, string About)? Needs(SessionStatus s, DateTimeOffset now, DateTimeOffset? failingSince = null)
    {
        var head = $"{s.Repo} #{s.Issue}{(s.Title.Length > 0 ? $": {s.Title}" : "")}";
        var issue = $"https://github.com/{s.Repo}/issues/{s.Issue}";
        var where = string.IsNullOrEmpty(s.CloudSessionUrl) ? issue : $"{s.CloudSessionUrl}\n{issue}";
        if (s.Status == "blocked")
        {
            var asked = string.IsNullOrWhiteSpace(s.Question) ? "The worker asked a question in its session." : s.Question.Trim();
            return ("question", $"Needs an answer\n{head}\n\n{Cut(asked)}\n\n{where}\n\nReply to this message to answer.", s.Question ?? "");
        }
        if (s.HelpAsking)
            return ("help", $"Needs approval\n{head}\n\nThe worker asks for local help: {s.Help}\n\n{issue}", s.Help ?? "");
        if (s.Status is "waiting" or "helping") return null;
        if (s is { PrStatus: "failed" or "conflicted", PrNumber: int red } && now - failingSince > FixingAfter)
            return ("failing", $"Not getting fixed\n{head}\n\nPR #{red} has had {(s.PrStatus == "failed" ? "failed checks" : "conflicts")} for {(int)(now - failingSince.Value).TotalHours} hours.\n\n{s.PrUrl ?? issue}\n\nReply to this message to write to the worker.", $"{red}");
        if (s is { PrStatus: "ready", PrDraft: false, PrNumber: int pr })
            return ("ready", $"Ready to merge\n{head}\n\nPR #{pr} is green and waits for you.\n\n{s.PrUrl ?? issue}\n\nReply to this message to write to the worker.", $"{pr}");
        if (s.PrNumber is null && s.PrStatus is not ("failed" or "conflicted") && now - s.StartedAt > StuckAfter)
            return ("stuck", $"May be stuck\n{head}\n\nIt has worked for {(int)(now - s.StartedAt.Value).TotalHours} hours and has no PR yet.\n\n{where}\n\nReply to this message to write to the worker.", "");
        return null;

        static string Cut(string text) => text.Length <= MaxText - 600 ? text : text[..(MaxText - 600)] + "…";
    }

    private static IReadOnlyList<(string Text, string Data)>? Buttons(string kind, string about) => kind switch
    {
        "help" => [("Approve", "approve"), ("Decline", "decline")],
        "ready" => [("Merge", $"merge:{about}")],   // the PR number
        _ => null,
    };

    private static string Label(string kind) => kind switch
    {
        "help" => "needs approval",
        "failing" => "PR not getting fixed",
        "ready" => "ready to merge",
        "stuck" => "may be stuck",
        _ => "needs an answer",
    };

    /// <summary>
    /// Sends one message for each session that newly needs the user, and forgets the ones that no longer do. Called
    /// with the sessions of each pass. Never throws: a message that was not sent is tried again on the next pass.
    /// </summary>
    public async Task NotifyAsync(IReadOnlyList<SessionStatus> sessions)
    {
        if (chat is not long to) return;
        await gate.WaitAsync();
        try
        {
            var state = doc ??= await store.LoadTelegramAsync();
            var changed = false;
            var needed = new HashSet<string>();
            var now = DateTimeOffset.UtcNow;
            var red = sessions.Where(s => s.PrStatus is "failed" or "conflicted").Select(s => LocalDoc.Key(s.Repo, s.Issue)).ToHashSet();
            foreach (var key in red) changed |= state.Failing.TryAdd(key, now);
            foreach (var key in state.Failing.Keys.Where(k => !red.Contains(k)).ToList()) changed |= state.Failing.Remove(key);
            foreach (var session in sessions)
            {
                var key = LocalDoc.Key(session.Repo, session.Issue);
                if (Needs(session, now, state.Failing.TryGetValue(key, out var since) ? since : null) is not var (kind, text, about)) continue;
                needed.Add(key);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(about)))[..16];
                if (state.Sent.TryGetValue(key, out var sent) && sent.Kind == kind && sent.Hash == hash) continue;
                try
                {
                    var id = await api.SendAsync(to, text, Buttons(kind, about), CancellationToken.None);
                    state.Sent[key] = new TelegramNote { MessageId = id, Kind = kind, Hash = hash };
                    changed = true;
                    await log.WriteLineAsync($"{DateTime.Now:T} told the user in Telegram about {key}: {Label(kind)}");
                }
                catch (Exception e) { await log.WriteLineAsync($"{DateTime.Now:T} could not tell the user in Telegram about {key}: {e.Message}"); }
            }
            foreach (var key in state.Sent.Keys.Where(k => !needed.Contains(k)).ToList())
            {
                state.Sent.Remove(key);
                changed = true;
            }
            if (changed) await store.SaveTelegramAsync(state);
        }
        catch (Exception e) { await log.WriteLineAsync($"{DateTime.Now:T} Telegram notifications failed: {e.Message}"); }
        finally { gate.Release(); }
    }

    /// <summary>Tells the user something, such as the result of a command they sent from Telegram. Never throws.</summary>
    public async Task SayAsync(string text)
    {
        if (chat is not long to) return;
        try { await api.SendAsync(to, text.Length <= MaxText ? text : text[..MaxText] + "…", null, CancellationToken.None); }
        catch (Exception e) { await log.WriteLineAsync($"{DateTime.Now:T} could not write to Telegram: {e.Message}"); }
    }

    /// <summary>Reads what the user writes, until cancelled. A failure is logged and the read tried again.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                long offset;
                await gate.WaitAsync(ct);
                try { offset = (doc ??= await store.LoadTelegramAsync()).Offset; }
                finally { gate.Release(); }
                foreach (var update in await api.UpdatesAsync(offset, 50, ct))
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        // The offset moves first: an update that fails is not read again and again.
                        doc!.Offset = update.Id + 1;
                        await store.SaveTelegramAsync(doc);
                        await HandleAsync(update, ct);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        await log.WriteLineAsync($"{DateTime.Now:T} could not handle a Telegram message: {e.Message}");
                    }
                    finally { gate.Release(); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                await log.WriteLineAsync($"{DateTime.Now:T} could not read Telegram: {e.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Acts on one update. The caller holds the gate and has loaded the document.</summary>
    public async Task HandleAsync(TelegramUpdate update, CancellationToken ct)
    {
        var state = doc ??= await store.LoadTelegramAsync();
        if (update.ChatId == 0) return;
        if (chat is not long allowed)
        {
            // Not set up yet: anyone who writes learns their chat id, and nothing else happens.
            if (update.CallbackId is null)
                await api.SendAsync(update.ChatId, $"This chat's id is {update.ChatId}. Set ORC_TELEGRAM_CHAT_ID={update.ChatId} for the orchestrator agent and restart it.", null, ct);
            await log.WriteLineAsync($"{DateTime.Now:T} Telegram chat {update.ChatId} wrote to the bot. Set ORC_TELEGRAM_CHAT_ID={update.ChatId} to use it");
            return;
        }
        if (update.ChatId != allowed)
        {
            await log.WriteLineAsync($"{DateTime.Now:T} ignored a Telegram message from chat {update.ChatId}, which is not ORC_TELEGRAM_CHAT_ID");
            return;
        }

        if (update.CallbackId is { } callback)
        {
            var on = state.Sent.FirstOrDefault(kv => kv.Value.MessageId == update.About);
            (string? Type, int? Pr, string Said) pressed = (on.Value?.Kind, update.CallbackData) switch
            {
                ("help", "approve") => ("help_approve", null, "Approving…"),
                ("help", "decline") => ("help_decline", null, "Declining…"),
                ("ready", { } data) when data.StartsWith("merge:", StringComparison.Ordinal) && int.TryParse(data[6..], out var pr) => ("merge", pr, "Merging…"),
                _ => (null, null, "This does not wait any more."),
            };
            if (pressed.Type is not null) await QueueAsync(pressed.Type, on.Key, pressed.Pr is int n ? JsonSerializer.SerializeToElement(n) : null);
            await api.AnswerCallbackAsync(callback, pressed.Said, ct);
            return;
        }

        var text = update.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        if (text.StartsWith('/'))
        {
            switch (text.Split(' ', '@')[0])
            {
                case "/start" or "/status":
                    var waiting = state.Sent.Select(kv => $"{kv.Key}: {Label(kv.Value.Kind)}").ToList();
                    await api.SendAsync(allowed, waiting.Count == 0 ? "Nothing needs you right now." : $"Waiting for you:\n{string.Join('\n', waiting)}", null, ct);
                    return;
                case "/new":
                    state.ChatSession = null;
                    await store.SaveTelegramAsync(state);
                    await api.SendAsync(allowed, "New conversation: your next message starts from scratch.", null, ct);
                    return;
                case "/pause":
                    await QueueAsync("pause_all", null, null);
                    return;
                case "/resume":
                    await QueueAsync("resume_all", null, null);
                    return;
                case "/park" or "/release" when state.Sent.FirstOrDefault(kv => kv.Value.MessageId == update.About).Key is { } session:
                    await QueueAsync(text.StartsWith("/park", StringComparison.Ordinal) ? "block_session" : "release", session, null);
                    return;
                case "/park" or "/release":
                    await api.SendAsync(allowed, "Send that as a reply to the message of the session, while it still waits for you.", null, ct);
                    return;
                default:
                    await api.SendAsync(allowed, "/status lists what waits for you. /pause and /resume pause and resume all repos. "
                        + "To answer a question or write to a worker, reply to its message. /park or /release as a reply parks or releases its issue. "
                        + "Any other message goes to Claude on the orchestrator's machine; /new starts a new conversation with it.", null, ct);
                    return;
            }
        }

        string key;
        if (update.About is long about)
        {
            var on = state.Sent.FirstOrDefault(kv => kv.Value.MessageId == about);
            if (on.Key is null)
            {
                await api.SendAsync(allowed, "That message is out of date, so this was not sent. /status lists what waits for you.", null, ct);
                return;
            }
            if (on.Value.Kind == "help")
            {
                await api.SendAsync(allowed, "Use the Approve or Decline button of that message.", null, ct);
                return;
            }
            key = on.Key;
        }
        else if (assistant is not null)
        {
            // Not about a session: Claude answers. It can take minutes, so the answer is sent when it is there.
            LastAsk = AskAsync(allowed, text);
            return;
        }
        else
        {
            // A plain message is the answer when only one question waits.
            var questions = state.Sent.Where(kv => kv.Value.Kind == "question").Select(kv => kv.Key).ToList();
            if (questions.Count != 1)
            {
                await api.SendAsync(allowed, questions.Count == 0
                    ? "No session waits for an answer, so this was not sent to anyone."
                    : $"{questions.Count} sessions wait for an answer ({string.Join(", ", questions)}). Reply to the message of the one you answer.", null, ct);
                return;
            }
            key = questions[0];
        }
        if (text.Length > MaxAnswer)
        {
            await api.SendAsync(allowed, $"That is too long: a message to a session has at most {MaxAnswer} letters.", null, ct);
            return;
        }
        await QueueAsync("message", key, JsonSerializer.SerializeToElement(text));
    }

    // The agent applies the command on its next pass, which a queued command starts within seconds, and says the result here.
    // Asks the assistant and sends its answer. Never throws: it runs on its own, after the message was handled.
    private async Task AskAsync(long to, string prompt)
    {
        await Task.Yield();   // the caller holds the gate
        await asking.WaitAsync();
        using var done = new CancellationTokenSource();
        var typing = TypeAsync(to, done.Token);
        try
        {
            string? session;
            await gate.WaitAsync();
            try { session = (doc ??= await store.LoadTelegramAsync()).ChatSession; }
            finally { gate.Release(); }
            await log.WriteLineAsync($"{DateTime.Now:T} Telegram: asking Claude ({(session is null ? "new conversation" : $"conversation {session}")}): {prompt}");
            var (answer, next) = await assistant!.AskAsync(prompt, session, CancellationToken.None);
            await gate.WaitAsync();
            try
            {
                if (doc!.ChatSession == session && next != session)   // a /new sent meanwhile wins
                {
                    doc.ChatSession = next;
                    await store.SaveTelegramAsync(doc);
                }
            }
            finally { gate.Release(); }
            done.Cancel();
            for (var at = 0; at < answer.Length; at += MaxText)
                await api.SendAsync(to, answer.Substring(at, Math.Min(MaxText, answer.Length - at)), null, CancellationToken.None);
            await log.WriteLineAsync($"{DateTime.Now:T} Telegram: sent Claude's answer ({answer.Length} letters)");
        }
        catch (Exception e)
        {
            await log.WriteLineAsync($"{DateTime.Now:T} Telegram: Claude could not answer: {e.Message}");
            await SayAsync($"Claude could not answer: {e.Message}");
        }
        finally
        {
            done.Cancel();
            await typing;
            asking.Release();
        }
    }

    // Telegram shows "typing…" for five seconds at a time.
    private async Task TypeAsync(long to, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await api.TypingAsync(to, ct);
                await Task.Delay(TimeSpan.FromSeconds(4), ct);
            }
        }
        catch (Exception) { /* only a hint: the answer still comes */ }
    }

    private async Task QueueAsync(string type, string? key, JsonElement? value)
    {
        var at = key?.LastIndexOf('#') ?? -1;
        await store.QueueCommandAsync(new CommandDoc
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = type,
            Repo = key?[..at],
            Issue = key is null ? null : int.Parse(key[(at + 1)..]),
            Value = value,
            CreatedAt = DateTimeOffset.UtcNow,
            By = Sender,
        });
        await log.WriteLineAsync($"{DateTime.Now:T} Telegram: queued {type}{(key is null ? "" : $" for {key}")}");
    }

    /// <summary>The author of the commands queued from Telegram. Their results are said back there.</summary>
    public const string Sender = "telegram";
}
