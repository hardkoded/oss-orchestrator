using OssOrchestrator.Agent;

namespace OssOrchestrator.Tests;

public class TelegramTests
{
    private const string Repo = "hardkoded/e2e-dotnet";
    private const long Chat = 42;

    private readonly FakeApi api = new();
    private readonly FakeStore store = new();

    private TelegramBot Bot(long? chat = Chat, ITelegramAssistant? assistant = null) => new(api, chat, store, TextWriter.Null, assistant);

    private static SessionStatus Question(int issue, string? question = "Which one?") =>
        new() { Repo = Repo, Issue = issue, Title = "A bug", Status = "blocked", Question = question };

    private static SessionStatus Help(int issue) =>
        new() { Repo = Repo, Issue = issue, Status = "help-asking", Help = "agent-tests", HelpAsking = true };

    private static TelegramUpdate Text(string text, long? replyTo = null, long chat = Chat) => new(1, chat, text, replyTo);

    [Fact]
    public async Task A_question_is_told_once_and_again_when_it_changes()
    {
        var bot = Bot();
        await bot.NotifyAsync([Question(7)]);
        await bot.NotifyAsync([Question(7)]);
        Assert.Single(api.Sent);
        Assert.Contains("Which one?", api.Sent[0].Text);
        Assert.Contains($"{Repo} #7: A bug", api.Sent[0].Text);
        Assert.Null(api.Sent[0].Buttons);

        await bot.NotifyAsync([Question(7, "And now?")]);
        Assert.Equal(2, api.Sent.Count);
    }

    [Fact]
    public async Task A_session_that_needs_nothing_is_not_told_and_an_answered_one_is_forgotten()
    {
        var bot = Bot();
        await bot.NotifyAsync([new SessionStatus { Repo = Repo, Issue = 7, Status = "cloud" }]);
        Assert.Empty(api.Sent);

        await bot.NotifyAsync([Question(7)]);
        await bot.NotifyAsync([new SessionStatus { Repo = Repo, Issue = 7, Status = "cloud" }]);
        Assert.Empty(store.Doc.Sent);

        // The same question asked again later is new.
        await bot.NotifyAsync([Question(7)]);
        Assert.Equal(2, api.Sent.Count);
    }

    [Fact]
    public async Task A_message_that_was_not_sent_is_tried_again()
    {
        var bot = Bot();
        api.Fail = true;
        await bot.NotifyAsync([Question(7)]);
        Assert.Empty(store.Doc.Sent);

        api.Fail = false;
        await bot.NotifyAsync([Question(7)]);
        Assert.Single(api.Sent);
    }

    [Fact]
    public async Task A_reply_to_a_question_is_queued_as_a_message_to_its_session()
    {
        var bot = Bot();
        await bot.NotifyAsync([Question(7), Question(8)]);

        await bot.HandleAsync(Text(" The second. ", replyTo: api.Sent[1].Id), default);

        var cmd = Assert.Single(store.Queued);
        Assert.Equal(("message", Repo, 8, TelegramBot.Sender), (cmd.Type, cmd.Repo, cmd.Issue, cmd.By));
        Assert.Equal("The second.", cmd.Value!.Value.GetString());
        Assert.False(cmd.Processed);
    }

    [Fact]
    public async Task A_plain_message_answers_the_only_question_and_no_other()
    {
        var bot = Bot();
        await bot.HandleAsync(Text("hello"), default);
        Assert.Empty(store.Queued);

        await bot.NotifyAsync([Question(7), Help(9)]);
        await bot.HandleAsync(Text("yes"), default);
        Assert.Equal(7, Assert.Single(store.Queued).Issue);

        await bot.NotifyAsync([Question(7), Question(8), Help(9)]);
        await bot.HandleAsync(Text("yes"), default);
        Assert.Single(store.Queued);
        Assert.Contains("Reply to the message", api.Sent[^1].Text);
    }

    [Fact]
    public async Task A_reply_to_a_message_that_no_longer_waits_is_not_sent()
    {
        var bot = Bot();
        await bot.NotifyAsync([Question(7)]);
        var id = api.Sent[0].Id;
        await bot.NotifyAsync([]);

        await bot.HandleAsync(Text("yes", replyTo: id), default);
        Assert.Empty(store.Queued);
    }

    [Theory]
    [InlineData("approve", "help_approve")]
    [InlineData("decline", "help_decline")]
    public async Task A_button_of_a_help_request_queues_the_decision(string data, string type)
    {
        var bot = Bot();
        await bot.NotifyAsync([Help(9)]);
        Assert.Equal(["Approve", "Decline"], api.Sent[0].Buttons!.Select(b => b.Text));

        await bot.HandleAsync(new TelegramUpdate(1, Chat, null, api.Sent[0].Id, "cb", data), default);

        var cmd = Assert.Single(store.Queued);
        Assert.Equal((type, Repo, 9), (cmd.Type, cmd.Repo, cmd.Issue));
        Assert.Single(api.Answered);

        // A reply in words does not decide.
        await bot.HandleAsync(Text("ok", replyTo: api.Sent[0].Id), default);
        Assert.Single(store.Queued);
    }

    private static SessionStatus Ready(int issue, int pr = 30) => new()
    {
        Repo = Repo, Issue = issue, Status = "cloud", PrStatus = "ready", PrNumber = pr, PrUrl = $"https://github.com/{Repo}/pull/{pr}",
        StartedAt = DateTimeOffset.UtcNow.AddHours(-20),
    };

    [Fact]
    public async Task A_pr_that_is_ready_to_merge_is_told_once_for_each_time_it_gets_ready()
    {
        var bot = Bot();
        await bot.NotifyAsync([Ready(7)]);
        await bot.NotifyAsync([Ready(7)]);
        Assert.Contains("Ready to merge", Assert.Single(api.Sent).Text);
        Assert.Contains($"{Repo}/pull/30", api.Sent[0].Text);

        // Building again after a push, then green again.
        var building = Ready(7);
        building.PrStatus = "building";
        await bot.NotifyAsync([building]);
        await bot.NotifyAsync([Ready(7)]);
        Assert.Equal(2, api.Sent.Count);
    }

    [Fact]
    public void A_draft_a_waiting_session_and_a_question_are_not_ready_to_merge()
    {
        var now = DateTimeOffset.UtcNow;
        var draft = Ready(7);
        draft.PrDraft = true;
        Assert.Null(TelegramBot.Needs(draft, now));

        var waiting = Ready(7);
        waiting.Status = "waiting";
        Assert.Null(TelegramBot.Needs(waiting, now));

        var asked = Ready(7);
        asked.Status = "blocked";
        Assert.Equal("question", TelegramBot.Needs(asked, now)?.Kind);
    }

    [Fact]
    public void A_session_with_no_pr_after_ten_hours_may_be_stuck()
    {
        var now = DateTimeOffset.UtcNow;
        SessionStatus Working(double hours, int? pr = null) =>
            new() { Repo = Repo, Issue = 7, Status = "cloud", PrNumber = pr, StartedAt = now.AddHours(-hours) };

        Assert.Equal("stuck", TelegramBot.Needs(Working(11), now)?.Kind);
        Assert.Null(TelegramBot.Needs(Working(9), now));
        Assert.Null(TelegramBot.Needs(Working(11, pr: 30), now));
        // A session the agent did not launch has no start time.
        Assert.Null(TelegramBot.Needs(new SessionStatus { Repo = Repo, Issue = 7, Status = "cloud" }, now));
    }

    [Fact]
    public async Task A_reply_to_a_ready_or_stuck_message_writes_to_its_worker()
    {
        var bot = Bot();
        await bot.NotifyAsync([Ready(7)]);

        await bot.HandleAsync(Text("Rebase first", replyTo: api.Sent[0].Id), default);
        Assert.Equal(("message", 7), (store.Queued.Single().Type, store.Queued[0].Issue));

        // A plain message is not an answer to it.
        await bot.HandleAsync(Text("hello"), default);
        Assert.Single(store.Queued);
    }

    [Fact]
    public async Task The_merge_button_of_a_ready_pr_queues_its_merge()
    {
        var bot = Bot();
        await bot.NotifyAsync([Ready(7, pr: 31)]);
        var (text, data) = Assert.Single(api.Sent[0].Buttons!);
        Assert.Equal("Merge", text);

        await bot.HandleAsync(new TelegramUpdate(1, Chat, null, api.Sent[0].Id, "cb", data), default);

        var cmd = Assert.Single(store.Queued);
        Assert.Equal(("merge", Repo, 7, 31), (cmd.Type, cmd.Repo, cmd.Issue, cmd.Value!.Value.GetInt32()));

        // The PR is merged or changed: the old button does nothing.
        await bot.NotifyAsync([]);
        await bot.HandleAsync(new TelegramUpdate(2, Chat, null, api.Sent[0].Id, "cb", data), default);
        Assert.Single(store.Queued);
        Assert.Equal(2, api.Answered.Count);
    }

    [Fact]
    public async Task A_pr_that_stays_red_is_told_after_two_hours()
    {
        var bot = Bot();
        var red = Ready(7);
        red.PrStatus = "failed";
        await bot.NotifyAsync([red]);
        Assert.Empty(api.Sent);
        Assert.True(store.Doc.Failing.ContainsKey($"{Repo}#7"));

        store.Doc.Failing[$"{Repo}#7"] = DateTimeOffset.UtcNow.AddHours(-3);
        await bot.NotifyAsync([red]);
        await bot.NotifyAsync([red]);
        Assert.Contains("failed checks for 3 hours", Assert.Single(api.Sent).Text);

        // Green again: the clock starts over.
        await bot.NotifyAsync([Ready(7)]);
        Assert.Empty(store.Doc.Failing);
    }

    [Fact]
    public async Task Pause_and_resume_queue_the_commands_for_all_repos()
    {
        var bot = Bot();
        await bot.HandleAsync(Text("/pause"), default);
        await bot.HandleAsync(Text("/resume"), default);
        Assert.Equal(["pause_all", "resume_all"], store.Queued.Select(c => c.Type));
        Assert.All(store.Queued, c => Assert.Equal((null, null, TelegramBot.Sender), (c.Repo, c.Issue, c.By)));
    }

    [Theory]
    [InlineData("/park", "block_session")]
    [InlineData("/release", "release")]
    public async Task Park_and_release_need_a_reply_to_the_message_of_a_session(string text, string type)
    {
        var bot = Bot();
        await bot.NotifyAsync([Question(7)]);

        await bot.HandleAsync(Text(text), default);
        Assert.Empty(store.Queued);

        await bot.HandleAsync(Text(text, replyTo: api.Sent[0].Id), default);
        Assert.Equal((type, Repo, 7), (store.Queued.Single().Type, store.Queued[0].Repo, store.Queued[0].Issue));
    }

    [Fact]
    public async Task A_message_that_is_not_a_reply_goes_to_claude_and_the_conversation_continues()
    {
        var claude = new FakeAssistant();
        var bot = Bot(assistant: claude);
        await bot.NotifyAsync([Question(7)]);

        await bot.HandleAsync(Text("What is stuck?"), default);
        await bot.LastAsk;
        await bot.HandleAsync(Text("And why?"), default);
        await bot.LastAsk;

        Assert.Equal([("What is stuck?", null), ("And why?", "s1")], claude.Asked);
        Assert.Equal("answer to And why?", api.Sent[^1].Text);
        Assert.Equal("s2", store.Doc.ChatSession);
        // The only question that waits is not answered by it.
        Assert.Empty(store.Queued);

        // A reply still goes to its session.
        await bot.HandleAsync(Text("The first.", replyTo: api.Sent[0].Id), default);
        Assert.Equal("message", store.Queued.Single().Type);
        Assert.Equal(2, claude.Asked.Count);
    }

    [Fact]
    public async Task New_starts_a_new_conversation_and_a_long_answer_is_sent_in_parts()
    {
        var claude = new FakeAssistant { Answer = new string('x', 9000) };
        var bot = Bot(assistant: claude);
        await bot.HandleAsync(Text("One"), default);
        await bot.LastAsk;
        Assert.Equal([3900, 3900, 1200], api.Sent.Select(m => m.Text.Length));

        await bot.HandleAsync(Text("/new"), default);
        await bot.HandleAsync(Text("Two"), default);
        await bot.LastAsk;
        Assert.Null(claude.Asked[^1].Session);
    }

    [Fact]
    public async Task A_failure_of_claude_is_said_and_another_chat_never_reaches_it()
    {
        var claude = new FakeAssistant { Fail = true };
        var bot = Bot(assistant: claude);
        await bot.HandleAsync(Text("One"), default);
        await bot.LastAsk;
        Assert.Contains("Claude could not answer", api.Sent.Single().Text);

        await bot.HandleAsync(Text("One", chat: 99), default);
        await bot.LastAsk;
        Assert.Single(claude.Asked);
    }

    [Fact]
    public void A_claude_turn_is_read_only_and_resumes_its_conversation()
    {
        var first = ClaudeAssistant.Args("Hi", null).ToList();
        Assert.Equal(["-p", "Hi", "--output-format", "json", "--permission-mode", "default", "--setting-sources", "user", "--strict-mcp-config"], first.Take(9));
        Assert.DoesNotContain("--resume", first);
        Assert.DoesNotContain("bypassPermissions", first);
        Assert.DoesNotContain("--dangerously-skip-permissions", first);

        // Nothing that writes is allowed, and the tools that write are refused by name.
        var allowed = first.Skip(first.IndexOf("--allowedTools") + 1).TakeWhile(a => !a.StartsWith("--")).ToList();
        Assert.Equal(ClaudeAssistant.ReadOnly, allowed);
        Assert.DoesNotContain(allowed, a => a is "Bash" or "Write" or "Edit" || a.Contains("gh api") || a.Contains("merge") || a.Contains("commit"));
        var refused = first.Skip(first.IndexOf("--disallowedTools") + 1).TakeWhile(a => !a.StartsWith("--")).ToList();
        Assert.Equal(["Write", "Edit", "NotebookEdit", "Bash(*--output*)"], refused);

        var more = ClaudeAssistant.Args("Hi", "abc", ["Bash(gh pr merge:*)"]).ToList();
        Assert.Contains("Bash(gh pr merge:*)", more.Skip(more.IndexOf("--allowedTools")).TakeWhile(a => a != "--disallowedTools"));
        Assert.Equal(["--resume", "abc"], more.TakeLast(2));

        Assert.Equal(("pong", "abc"), ClaudeAssistant.Parse("""{"type":"result","is_error":false,"result":" pong ","session_id":"abc"}"""));
        Assert.Null(ClaudeAssistant.Parse("Error: not logged in"));
    }

    [Fact]
    public async Task Another_chat_is_ignored()
    {
        var bot = Bot();
        await bot.NotifyAsync([Question(7), Help(9)]);
        var sent = api.Sent.Count;

        await bot.HandleAsync(Text("yes", replyTo: api.Sent[0].Id, chat: 99), default);
        await bot.HandleAsync(new TelegramUpdate(2, 99, null, api.Sent[1].Id, "cb", "approve"), default);

        Assert.Empty(store.Queued);
        Assert.Equal(sent, api.Sent.Count);
    }

    [Fact]
    public async Task Without_a_chat_the_bot_only_says_the_chat_id()
    {
        var bot = Bot(chat: null);
        await bot.NotifyAsync([Question(7)]);
        Assert.Empty(api.Sent);

        await bot.HandleAsync(Text("/start", chat: 99), default);
        Assert.Equal(99, api.Sent.Single().Chat);
        Assert.Contains("ORC_TELEGRAM_CHAT_ID=99", api.Sent[0].Text);
        Assert.Empty(store.Queued);
    }

    [Fact]
    public async Task Status_lists_what_waits()
    {
        var bot = Bot();
        await bot.HandleAsync(Text("/status"), default);
        Assert.Contains("Nothing needs you", api.Sent[^1].Text);

        await bot.NotifyAsync([Question(7), Help(9)]);
        await bot.HandleAsync(Text("/status"), default);
        Assert.Contains($"{Repo}#7: needs an answer", api.Sent[^1].Text);
        Assert.Contains($"{Repo}#9: needs approval", api.Sent[^1].Text);
    }

    private sealed class FakeApi : ITelegramApi
    {
        public List<(long Id, long Chat, string Text, IReadOnlyList<(string Text, string Data)>? Buttons)> Sent { get; } = [];
        public List<string> Answered { get; } = [];
        public bool Fail { get; set; }

        public Task<long> SendAsync(long chat, string text, IReadOnlyList<(string Text, string Data)>? buttons, CancellationToken ct)
        {
            if (Fail) throw new InvalidOperationException("Telegram sendMessage failed: no network");
            Sent.Add((100 + Sent.Count, chat, text, buttons));
            return Task.FromResult(Sent[^1].Id);
        }

        public Task<IReadOnlyList<TelegramUpdate>> UpdatesAsync(long offset, int timeoutSec, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TelegramUpdate>>([]);

        public Task AnswerCallbackAsync(string id, string text, CancellationToken ct)
        {
            Answered.Add(id);
            return Task.CompletedTask;
        }

        public Task TypingAsync(long chat, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeAssistant : ITelegramAssistant
    {
        public List<(string Prompt, string? Session)> Asked { get; } = [];
        public string? Answer { get; set; }
        public bool Fail { get; set; }

        public Task<(string Answer, string? Session)> AskAsync(string prompt, string? session, CancellationToken ct)
        {
            Asked.Add((prompt, session));
            if (Fail) throw new InvalidOperationException("claude did not start");
            return Task.FromResult((Answer ?? $"answer to {prompt}", (string?)$"s{Asked.Count}"));
        }
    }

    private sealed class FakeStore : ITelegramStore
    {
        public TelegramDoc Doc { get; } = new();
        public List<CommandDoc> Queued { get; } = [];
        public Task<TelegramDoc> LoadTelegramAsync() => Task.FromResult(Doc);
        public Task SaveTelegramAsync(TelegramDoc doc) => Task.CompletedTask;
        public Task QueueCommandAsync(CommandDoc cmd) { Queued.Add(cmd); return Task.CompletedTask; }
    }
}
