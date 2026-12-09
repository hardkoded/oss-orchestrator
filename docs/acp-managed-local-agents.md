# ACP managed local agents — dump for a blogpost

> Purpose: everything another agent (or human) needs to write a blogpost about how
> oss-orchestrator learned to run and drive local coding agents over ACP.
> Written from the implementer's notes, live logs, and git history, Dec 2026.
> Repo: `hardkoded/oss-orchestrator` (.NET 10, C#). ACP server used: `fx acp`
> (fx docs: https://fx.sh/docs/using-fx/acp).

## TL;DR

oss-orchestrator runs one Claude/fx worker per GitHub issue, tracked in a dashboard.
It already had *cloud* workers it could launch and message, and *local* workers a
human started by hand in a terminal — but for local workers it could only leave
messages in a queue for the worker to poll. Adding ACP (Agent Client Protocol)
with fx as the agent gave the orchestrator a programmatic handle on a local
agent: it can **spawn** it in a fresh git worktree with a chosen model, **send**
it prompts (including steering mid-turn), **read** everything it says and does
(streamed updates → dashboard transcript), **retune** it live (model/provider/
effort/permission), **resume** it after orchestrator restarts, and **clean up**
its worktree when it finishes. Local agents became first-class, configured by
dashboard profiles instead of by whatever a human happened to type in a terminal.

The interesting parts for a blog are not the protocol boilerplate — they're the
operational edges: an interrupted turn doesn't resume itself, fx silently
requires a `headers: []` field or it drops your MCP servers, Windows-seeded
paths in the database broke a Mac, and a transcript you can actually read
(`execute - shell: gh issue view …`) beats correlating call ids.

## The system before ACP

oss-orchestrator has three moving parts:

- **Agent** (`src/OssOrchestrator.Agent`): a local console process on the
  machine that has the repos checked out. Loop: read config + pending dashboard
  commands from Cosmos DB, look at GitHub (issues, PRs, labels), plan, launch
  or message sessions, write state back. Passes run on GitHub webhook events,
  on queued commands, on local-agent activity, and every 10 minutes as a safety
  net; at least 30 s apart.
- **Web** (`src/OssOrchestrator.Web`): ASP.NET Core (Razor Pages) dashboard on
  Azure App Service (F1, Linux, `DOTNETCORE|10.0`), Entra ID login, owner-only.
  No GitHub credentials. It talks to the agent only through Cosmos: commands in
  the `commands` container, state in `state`, profiles/config in `config`,
  webhook events in `events`.
- **Cloud workers**: the agent fires an Anthropic *routine* per issue; the
  resulting claude.ai cloud session is tracked by id and can be messaged later
  via `claude -p --cloud <id>` (`CloudSessions.SendAsync`). Because it owns the
  cloud session handle, the orchestrator can push messages ("the build is red",
  "your blockers are done").

Local agents arrived just before ACP work (commits `5f6c484`, `8331aff`,
`88ff94b`): the agent also hosts an unauthenticated, loopback-only MCP server
(`http://127.0.0.1:5391/mcp`) with four tools — `claim_issue`,
`report_needs_answer`, `update_issue_status`, `get_messages`. A human starts
Claude Code or fx in a terminal, runs the `/orc-worker` skill, the agent claims
an issue, gets the worker prompt (`Prompts/worker.md`), works in a worktree it
creates itself, opens a PR, and polls `get_messages` because **the orchestrator
cannot send to it** — messages are queued in a Cosmos document (`LocalDoc`) and
handed over only when the worker asks. That asymmetry (cloud: push; local:
poll) is the gap ACP closed.

Also in the pre-ACP window: a **Release** button (`546abef`). Releasing an
issue tells its cloud session to stop (a `claude -p --cloud` message), untracks
it, and parks it via the `blocked` GitHub label so nothing relaunches it. The
ordering lesson from that work — set the label *first*, then send the stop
message, or a failed send leaves the issue unparked — carried into the ACP code.

## Why ACP, why fx

The user pointed at https://fx.sh/docs/using-fx/acp. `fx acp` turns fx into an
ACP server over stdio that any ACP client (editor, or in our case a .NET agent
process) can drive:

- Launch flags per process: `--model <id>`, `--provider <name>`, `--effort`,
  `--permission-mode ask|auto|full-access`, `--fast/--ultrafast` (plus
  `--ask/--auto/--full-access/--yolo` shorthands).
- **Provider** = which backend serves the model in fx (`gateway` = Vercel AI
  Gateway, the default; also `google`, `codex`, `grok`, or a named custom
  connection). A model id belongs to its provider. This is fx-specific.
- `session/new` accepts an absolute `cwd` (binds the session to that workspace:
  files, project instructions/skills/MCP, and the cwd told to the model all
  follow it) and client-supplied `mcpServers`.
- One connection = one session, one prompt at a time; steering messages
  (`_meta.fx.steer: true`) can guide a running turn and complete with it.

Claude was considered ("a field called agent: fx or claude") and dropped for
now — deliberately fx-only. Claude Code 2.1.340 on the dev machine has no ACP
mode (`claude acp` just parses as a prompt); the standard bridge is Zed's
`@zed-industries/claude-code-acp` adapter, which our ACP client could drive
unchanged. That's a documented future hook, not built.

## ACP as implemented (the protocol surface we actually use)

Transport: newline-delimited JSON-RPC 2.0 over the subprocess's stdin/stdout.
Stdout is protocol-only; diagnostics go to stderr (drained into the agent log)
or `--log-file`.

Calls we make (`AcpClient.cs`, ~376 lines):

| Call | When | Notes |
|---|---|---|
| `initialize` | once per process | `protocolVersion: 1`, no fs/terminal caps. We read `agentCapabilities._meta.fx.steering` to learn whether steering prompts are supported. |
| `session/new` | launch | `{cwd: <worktree>, mcpServers: [{type:"http", name:"orc", url, headers: []}]}`. The `headers` field must be present (see bug #1). On rejection we retry once with no MCP servers rather than failing the launch. |
| `session/resume` | after agent restart | `{sessionId, cwd}` — reconnects to fx's saved session without replaying history and without us sending a prompt (we send our own continuation prompt; see below). |
| `session/prompt` | every message | `{sessionId, prompt:[{type:"text", text}]}`; blocks for the whole turn, subagents included. Steering variant adds `_meta.fx.steer:true`. |
| `session/set_config_option` | live profile edits | `{sessionId, configId, value}` for `model` / `provider` / `effort`. Fails `-32600` mid-turn → retried next pass. |
| `session/set_mode` | live permission edits | `{sessionId, modeId}` with `ask\|auto\|full-access`. |
| `session/cancel` (notification) | stop | Cancels the running prompt/permission waits. |
| `session/close` | stop | Best-effort (5 s), then the process is killed tree-wide. |

Notifications we consume (`session/update` → `params.update`):
`agent_message_chunk`, `user_message_chunk`, `tool_call`,
`tool_call_update`, plus ignored `agent_thought_chunk`, `usage_update`,
`session_info_update`, `available_commands_update`, `notice`.

One real captured `tool_call` update from fx (the ground truth for our
transcript format):

```json
{"sessionUpdate":"tool_call","toolCallId":"call_01a25bfc…","name":"shell",
 "title":"Running","kind":"execute","status":"pending",
 "rawInput":{"action":"run","command":"echo hi"},
 "_meta":{"fx":{"toolCall":{"internal":false}}}}
```

Incoming requests from the agent: `session/request_permission` is answered with
the first `allow*` option (with `--permission-mode full-access` fx normally
never asks; the handler is a safety net, and for other agents it means our
client effectively auto-approves). Everything else gets `-32601`.

Concurrency model inside `AcpClient`: a background reader loop completes
pending requests by id, routes notifications to a callback, and answers agent
requests. Outbound prompts go through a small pump queue: idle → normal
prompt; busy + steering supported → steering prompt; busy + no steering → wait
for the turn, then send. A steering prompt that loses the race with turn-end
(fx answers `-32600`, "dropped") is re-queued as a normal prompt.

## Architecture after ACP

```
┌─ Azure: Web dashboard ──Cosmos (config/profiles, commands, state)──┐
                    │                                   │
                    └──────────────┬────────────────────┘
                                   │  (agent polls/wakes)
                    ┌──────────────▼────────────────────┐
                    │ Agent (local machine)             │
                    │  passes: commands → launch managed│
                    │  ManagedAgents ──spawn──▶ fx acp ─┼─▶ worktree (git)
                    │  AcpClient (NDJSON/JSON-RPC)      │    cwd = worktree
                    │  MCP server :5391 (orc tools) ◀───┼── session/new mcpServers
                    │  CloudSessions (claude -p --cloud)│
                    └───────────────────────────────────┘
```

- **Profile** (`AgentProfileDoc`, Cosmos `config` container, id `agent-…`):
  `name`, `pwd` (folder under which worktrees are created), `repo`
  (`owner/name`), `model`, `provider`, `effort`, `permissionMode`
  (default `full-access`), `enabled`. Edited from the dashboard's **Agents**
  tab; the web app writes the document directly (same pattern as commands and
  webhook events — the database is the source of truth, the agent re-reads
  profiles every pass).
- **Session record** (`CloudDoc` in the `local` document): existing fields plus
  `Managed`, `ProfileId`, `Worktree`, `AcpSessionId`, `Transcript`.
  `SessionStatus` (state document, mirrored in web) carries the same fields so
  the dashboard can show managed state.
- **Concurrency bound**: one live session per enabled profile. N profiles =
  N simultaneous local workers; no global slot accounting (hand-started local
  claims already ignore work slots by design).
- **Worktrees** (`GitWorktree.cs`): path `<pwd>/<repo-short>-<issue>`,
  branch `fix/<issue>` (the first number in the branch name is how PRs get
  linked back to issues), created from `origin/main` after a best-effort fetch
  (falling back to `HEAD`). Refuses to touch an existing path.

## Lifecycle of a managed session

1. **Pass start** (`LaunchManagedAsync`, in `Program.cs`): load profiles;
   reconcile with live sessions. A managed session whose profile was deleted
   or disabled while it has no live connection is forgotten (worktree kept).
2. **Resume**: a managed session with no live connection (i.e. the agent
   restarted) is resumed — new `fx acp`, `initialize`, `session/resume` with
   the saved id, transcript buffer seeded from the stored tail — and then sent
   the continuation prompt (below). Resume failure forgets the session but
   keeps the worktree, and logs where it is.
3. **Launch**: claim the next free issue using the *same* core the MCP
   `claim_issue` tool uses (`OrcContext.ClaimAsync`, extracted so both paths
   claim identically: planner pick, in-progress label, session record, all
   under the claims semaphore). Create the worktree; spawn fx with the
   profile's flags; `session/new` in the worktree with the orc MCP server
   offered; save the ACP session id; send the worker prompt. The managed
   prompt variant (`LocalWork.Prompt(repo, issue, worktree)`) swaps two
   sentences: the worker is already in a worktree on `fix/<issue>` (it must
   not create another), and the orchestrator removes the worktree afterwards.
   Any failure rolls back claim + label + worktree — a failed launch claims
   nothing.
4. **Work**: updates stream into a capped in-memory transcript (12,000 chars).
   Passes flush it into the session record and the state document; arriving
   messages also wake a pass at most once a minute so the dashboard stays
   fresh. The worker still uses the MCP tools (`report_needs_answer`,
   `update_issue_status`, `get_messages`) because they're passed through
   `session/new` — the dashboard's "Needs answer" flow is unchanged.
5. **Messages from the orchestrator**: the pass's existing `SendToSessionAsync`
   gained a managed branch — over ACP when live (steering if busy), queued
   for `get_messages` when not. The dashboard also gained a free-text
   **message box on every session detail** (new `message` command): cloud →
   `claude -p --cloud`, managed → ACP, hand-started local → queue. This was
   a gap even before ACP: the dashboard had no way to send free text anywhere.
6. **Profile edits, no restart**: the wait between passes recomputes a hash
   of the profile list every 5 s and wakes a pass on change. Model/provider/
   effort/permission edits then apply to the *running* session via
   `session/set_config_option` / `session/set_mode` (between turns; a
   mid-turn `-32600` retries next pass, other failures are logged once and
   recorded so they aren't retried forever). Working-folder/repo edits can't
   move a live session, so they apply to its next session (logged once).
7. **End**: when the pass prunes a session (issue closed, or its PR merged/
   closed), a managed session is stopped (cancel + close + kill), its
   worktree removed, and its branch deleted too if the PR finished. Park and
   Release stop the ACP session but **keep** the worktree for the human.
   Transcript memory is discarded on every end path — it only ever lives as
   long as the session does.
8. **Idle watchdog**: every pass, a live session that is not mid-turn, has no
   question pending, and has been quiet ≥ 5 minutes is nudged with an idle
   prompt (max 3 nudges per quiet stretch; any activity resets). The prompt
   text explicitly covers the legitimate waits (waiting for my reply, waiting
   on other issues, polling `get_messages` for a ready PR).

The continuation prompt sent after resume (verbatim):

> The orchestrator restarted and your previous turn was interrupted. Continue
> working on this issue. If you were waiting for my reply to a question, do
> not proceed without it: restate the question if needed and wait.

Why it exists: an interrupted turn does **not** restart itself after
`session/resume`. Live evidence from the first managed session (#3092): the
fx session log ended `turn_interrupted` at an agent restart, the resumed
process sat at 0% CPU with a clean worktree and no PR, and nothing in the
system noticed — a human had to send "continue" by hand. The watchdog +
resume prompt are the "the agent should handle that for me" fix.

## Reading the transcript

First version showed `title ?? toolCallId` for tool calls — i.e. fx's transient
status word ("Running") or an opaque `call_01a25b…` id. Useless. The format
now (from the real captured update above; the fx *log file* has the same
information as `type` + `tool_name` + `arguments_json.command`):

```
· execute - shell: gh issue view 3092 --repo hardkoded/e2e-dotnet --comments; …
· execute - shell: echo hi (completed)
```

- type = `kind`, name = `name` (title only as fallback), command =
  `rawInput.command`, also accepting a `command` inside an `arguments_json`
  string or a `command_result`.
- Commands are flattened to one line, capped at 160 chars.
- Completion updates carry only the call id, so the runner remembers each
  call's (type, name, command) and reuses the label with `(completed)` /
  `(failed)` appended.
- Cost: ACP updates are a free byproduct of a turn already running (no model
  tokens); storage is the capped tail flushed at most once per pass
  (passes ≥ 30 s apart). Reading them back is just fx sending stored text.

## Bugs found live (the good blog material)

1. **fx requires `headers` on HTTP MCP servers.** First real smoke test:
   `session/new` with `{type:"http", name:"orc", url}` →
   `-32602 "Each HTTP MCP server requires headers"`. Our fallback (retry
   without MCP servers) would have silently produced a worker with no orc
   tools. Fix: send `"headers": []` (verified against real fx acp). Lesson:
   smoke the real server, not just your fake.
2. **The Agents tab never activated.** `site.js` `route()` has an allowlist
   of views (`backlog/activity/history/repos`); `#agents` fell back to
   Sessions. One-line fix, embarrassing class of bug: every new view must be
   added to the router list, the CSS pane rule, the nav, and the pane.
3. **Windows paths seeded in Cosmos broke the Mac.** Repo folders were seeded
   from the panel file on Windows as `C:\Source\hardkoded\e2e-dotnet`; claim
   prompts carried them verbatim and workers on macOS had to improvise
   ("the prompt path doesn't match this machine, so I'll map it" — in the fx
   logs). Fix: `RepoPaths.Normalize` maps `<drive>:\Source\…` → `~/Code/…`
   when that exists here, applied at config load and persisted back, plus in
   worktree/resume paths. Self-healing data migration in the loader.
4. **Resumed sessions idle forever** (see lifecycle): interrupted turn +
   resume-without-prompt = worker waits for a human who thinks the bot is
   working. Fixed with the continuation prompt and the idle watchdog.
5. **Testing a fake server deadlocked itself**: the fake fx polled for the
   permission answer while blocking the reader loop that would deliver it.
   Fixed by reading the answer line inside the handler. (Test-code bug, but
   exactly the class of thing NDJSON protocol tests trip on.)
6. **Release ordering** (pre-ACP, same family): stop-message-then-label meant
   a failed send skipped the `blocked` label entirely. Label first, then act;
   a later failure leaves the session tracked so the action can be retried.

## Testing

206 tests passing at the end (`dotnet test tests/OssOrchestrator.Tests`):

- `AcpClientTests`: a fake fx server over in-memory pipes — initialize
  (steering capability), `session/new` params (cwd, MCP server incl. the
  `headers` array), prompt + updates, **steering** a running turn, answering
  `session/request_permission` with the allow option, and
  `set_config_option`/`set_mode` payloads. Plus pure transcript-format tests
  against the real captured fx shapes.
- `ManagedAgentsTests`: real-git integration — create a temp repo, add a
  worktree on `fix/<n>`, refuse duplicates, remove worktree + branch; managed
  prompt variant; Windows→Mac path normalization (with/without `~/Code`);
  idle-watchdog decision table.
- `AgentProfileTests`: profile validation/trimming, dashboard message
  command validation.
- Existing suites (claim tools via in-memory store, planner, auth, webhooks)
  kept passing through the claim-core refactor.
- Manual smoke against real `fx acp`: initialize → session/new (caught
  bug #1) → one trivial shell turn (captured the real `tool_call` shape;
  ~15.7k input tokens for that throwaway turn, which is also a fair warning
  that a bare fx session's floor cost isn't zero).

## Deployment / operations notes

- No CI/CD and no GitHub continuous deployment are configured. Web deploys
  are manual: `dotnet publish -c Release`, zip, `az webapp deploy --type zip`
  to `app-oss-orch-56aie` in `rg-oss-orchestrator`; verify `RuntimeSuccessful`
  + site answering 302-to-login. Agent changes deploy by restarting the local
  agent process (front-end terminal); the dashboard can't tell which build
  the agent is — a stale agent silently answers "unknown command" to new
  commands, which bit us once.
- fx must be on the agent machine's PATH (`ORC_FX_PATH` overrides;
  `ORC_MCP_URL` configures the MCP endpoint offered to spawned sessions).
  Launch failures (missing fx, bad pwd, existing worktree path) roll back and
  log; they never half-claim an issue.
- Session files on disk: fx saves its own sessions under
  `~/.fx/sessions/v2/<id>/` (`log.jsonl` + `blobs/`), discoverable with
  `fx sessions` from the worktree. The worktree itself is the code.
  Don't `fx session resume` an id the orchestrator's `fx acp` owns — read
  with `fx session <id> --tail`, interact via the dashboard.

## Security / trust notes (say this part out loud in the post)

- Default permission mode is `full-access`: a managed worker runs commands on
  the user's machine without asking, like the cloud routine workers already
  did. That's the point of an unattended worker, but it is a real grant.
- Our ACP client auto-answers permission requests with the first allow
  option, so even `ask` profiles would not actually gate tool use today.
- The orc MCP server is unauthenticated loopback-only (Host + Origin checks);
  spawned fx sessions inherit the agent process's environment.
- The web tier still has no GitHub credentials and writes only Cosmos
  documents; profiles contain local paths and model names, validated as
  shape-only (full path, `owner/name`, mode allowlist) — existence is checked
  by the agent at launch.

## Decisions and trade-offs worth mentioning

- **fx only, for now.** Claude via its ACP adapter reuses the same client;
  not built. Provider/effort are fx launch flags and simply don't apply to a
  future Claude launcher.
- **One session per profile** is the concurrency knob — no slot accounting
  for managed locals (deliberate: the profile count is the limit).
- **Profiles are direct Cosmos writes**, not queued commands: simpler, and
  the agent re-reads them every pass (plus the 5 s hash watch that wakes it).
  The cost is polling `LoadAgentProfilesAsync` every 5 s while idle — a few
  RU/s at most for a handful of small documents.
- **Transcript lives in the session/state documents**, capped, not a separate
  store: the dashboard already reads state; a separate transcript store would
  be cleaner at scale and is the obvious next step if managed sessions grow.
- **Worktree pwd placement matters**: pointing a profile's folder at the repo
  clone itself nests worktrees inside the clone (visible in `git status`);
  outside the repo is cleaner. The UI doesn't stop you doing either.
- **Live-retune limits**: model/provider/effort/mode apply between turns
  (fx rejects `-32600` mid-turn; we retry silently next pass). Clearing a
  field back to blank does not reset a running session to fx's default.

## Commit timeline (the feature in 10 commits)

| Commit | What |
|---|---|
| `546abef` | Release button (pre-ACP groundwork: stop message + parked label ordering) |
| `c29cc4e` | Managed agents over ACP: profiles CRUD + Agents tab, runner, worktrees, message box |
| `7b2055d` | Web: let the Agents tab activate (router allowlist) |
| `e1c9139` | Agent: rewrite Windows repo folders to this machine's paths |
| `f667570` | Agent: apply profile edits without a restart (wake + live config) |
| `1c7b896` | Agent: wake passes ≤1/min while a managed agent talks |
| `25f246d` | Agent: drop an unused variable (warning cleanup) |
| `7424cdc` | Agent: continuation prompt after resume |
| `e1146b9` | Agent: idle watchdog nudges quiet sessions |
| `1bf89a2` | Agent: transcript shows type - name: command |

Key files: `src/OssOrchestrator.Agent/AcpClient.cs` (protocol client),
`ManagedAgents.cs` (runner: launch/resume/apply/idle/transcript ~470 lines),
`GitWorktree.cs`, `RepoPaths.cs`, `OrcTools.cs` (`OrcContext.ClaimAsync`),
`Program.cs` (pass integration: `LaunchManagedAsync`, message routing,
`MessageAsync`, wait-loop wake), web: `Data/OrcDb.cs` (`AgentProfileDoc`),
`Pages/Index.cshtml(.cs)` (Agents tab, message box).

## Suggested blog angles

- "Your orchestrator can now drive a local coding agent" — push vs poll:
  the moment local workers became addressable like cloud ones.
- "ACP in anger": NDJSON JSON-RPC, steering, config options mid-session —
  what fx actually sends (include the captured `tool_call` JSON).
- "The turn that never came back": resume semantics and why an interrupted
  turn needs an explicit continuation prompt + watchdog.
- "Headers: []" — interop papercuts when specs meet implementations.
- "C:\Source\…" — configuration is a time capsule; loaders should heal data.
- Transcripts people can read: `execute - shell: gh …` vs call ids.

## Future work mentioned along the way

- Claude agent kind via `claude-code-acp` adapter (same ACP client).
- Context usage from `usage_update` in the dashboard; auto-`/compact` near
  the limit (fx lists a `compact` command via `available_commands_update`).
- Orphan-worktree sweep in the Agents tab (dirs whose sessions are gone).
- Per-profile concurrency > 1; "preview next claim" dry-run per profile.
- A ping (ntfy/webhook) when a managed agent reports `needs-answer`.
- Transcript in its own document/container if managed sessions multiply.

