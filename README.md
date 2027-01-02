# oss-orchestrator

Orchestrates Claude Code sessions, one per GitHub issue, with a dashboard.

## Parts

- **Agent** (`src/OssOrchestrator.Agent`): runs locally. Wakes when GitHub reports a change (and polls every 10 minutes as a safety net), launches Claude sessions, watches PRs and CI, closes finished sessions, and reads commands from the queue. Claude sessions have to run on the machine that has the repos. It sends messages to cloud sessions with the Claude profile in `~/.claude-personal`, which must be signed in.
- **Web** (`src/OssOrchestrator.Web`): ASP.NET Core (Razor Pages) dashboard for desktop and phone. Shows the sessions that need you first, with PR status, the backlog and recent commands, and sends commands (pause, take new issues, park, work slots, max sessions). It has no GitHub credentials.
- **Queue**: Azure Storage Queue (web to agent commands, agent to web state).
- **Database**: Azure Cosmos DB free tier. Containers: `config`, `commands`, `state`, `events`.
- **Webhook**: GitHub calls `POST /webhooks/github` on the web app. It checks the signature and records the event in `events`. The agent reads that container through the change feed and runs a pass right away. The pass reads the real state from GitHub, so the event only says "look now".

## Local agents

The agent also runs an MCP server for agents you start yourself on the same machine, at `http://127.0.0.1:5391/mcp` (change it with `ORC_MCP_URL`; only loopback addresses work). It has no login. The dashboard shows the URL on the Repos tab. In dry run the tools change nothing.

A local agent claims an issue (`claim_issue`), which returns the worker prompt (`src/OssOrchestrator.Agent/Prompts/worker.md`). It reports a question with `report_needs_answer` and a wait with `update_issue_status`. The agent cannot send to it, so it reads messages about its PR with `get_messages`. A claim ignores work slots, max sessions and "Take new issues". The session then counts toward max sessions, and it never uses a work slot: work slots limit the cloud sessions only.

Who merges: workers never do. When a worker's PR holds nothing but bug fixes (no public API or default change), better error or log messages, package dependency changes, or changes users cannot notice (tests, refactoring, CI that publishes nothing, contributor notes), its worker labels it `ready-to-merge` and comments the commit it judged. The agent then squash-merges it, only if the PR is yours, targets the default branch, has no conflicts, unresolved threads or requested changes, has all checks green, is still at that commit, and no person wrote on it since. To stop a merge, remove the label or turn the PR into a draft: your own comments do not stop it, because workers use your GitHub account. Paused repos are not merged. You merge every other PR. Cloud sessions get the same rule from the routine's prompt on claude.ai, so a change to it has to be copied there.

Set up Claude Code once:

```
claude mcp add --scope user --transport http orc http://127.0.0.1:5391/mcp
ln -s "$PWD/skills/orc-worker" ~/.claude-personal/skills/orc-worker
```

Then run `/orc-worker owner/repo [issue]` in a new session.

## Adding a repo

`/new-repo name [upstream owner/repo]` (the skill in `skills/new-repo`, linked the same way) creates the repo on GitHub, registers the webhook, adds it to the cloud worker's scheduled task, and creates its two cloud scheduled tasks: the daily one that turns upstream commits into issues, and the nightly one that consolidates open issues nobody has started when one PR would solve them together. It gives you the entry to add to the `config` item in Cosmos, since no command adds a repo.

For fx:

```
fx mcp add orc http://127.0.0.1:5391/mcp
ln -s "$PWD/skills/orc-worker" ~/.fx/skills/orc-worker
```

## Agents the orchestrator runs itself

The dashboard's Agents tab holds profiles for local agents the orchestrator starts and controls itself over ACP with fx (`fx acp`, found on the PATH or at `ORC_FX_PATH`) or opencode (`opencode acp`, found on the PATH or at `ORC_OPENCODE_PATH`). A profile chooses its **agent** (fx by default, or opencode), and has a name, a working folder, a model (with optional provider, effort and permission mode for fx), the repo to claim tickets from, an on/off switch, and a live-session count. An enabled profile runs up to that many sessions at once (1 by default, at most 10; raising it starts more sessions on the next pass, lowering it starts nothing new — running sessions keep working until they end): each session claims the next free issue of its repo (the same claim a hand-started agent makes), creates a worktree under the working folder on branch `fix/<issue>`, starts the profile's agent there with the worker prompt, and streams what the agent says and does into the session's details. The model field holds fx's model id or, for opencode, a `provider/model` id; leaving it blank on an opencode profile uses `opencode/deepseek-v4.1-flash-free` (DeepSeek V4.1 Flash 1214 Free), which opencode applies as the session's model together with the optional effort (`low`, `high`, `max` or `default`) after the session is created. Opencode carries the provider in the model id and has no separate permission mode. The orc MCP tools reach the session through the ACP connection, so no per-agent MCP setup is needed for these.

The worktree is removed when the session ends for good (its PR is merged or closed, or the issue is closed), and the branch too when the PR is finished. Parking or releasing a managed session stops its ACP session but keeps the worktree for you. If the orchestrator restarts, it resumes the saved ACP session; when that fails, the session is forgotten and the worktree kept. Deleting or turning off a profile stops future sessions, not one already running.

The permission mode is the profile's for fx: `full-access` (the default) lets the worker run everything without asking, like a cloud worker; `ask` would leave its questions unanswered, since nobody is at a terminal. Editing a profile needs no restart: the agent notices within seconds and runs a pass, model, effort (and fx provider and permission mode) changes apply to a running session between turns, and working-folder, repo, host or agent changes apply to its next session. Messages from the dashboard reach a managed session as a prompt (steered into a running turn when the agent supports it — both fx and opencode do), a cloud session directly, and a hand-started local session through `get_messages` as before — the message box is in every session's details.

A profile's **Herdr space** opens each session as an interactive fx tab in that space of the Herdr app, instead of a hidden ACP process (the agent runs `herdr-app do tab.new` without focusing it; `ORC_HERDR_APP_PATH` overrides the executable, and the Herdr app must be open). The orchestrator claims the issue and creates the worktree like for a managed session, and the tab starts `fx` there with the profile's model, provider, effort and permission mode and the worker prompt. Herdr tabs are fx only, so an opencode profile cannot have a Herdr space. The worker reports through the `orc` MCP server, so `fx mcp add` must have been done once. The tab is not managed: a dashboard message is typed into it while it can be reached (otherwise kept for `get_messages`), and the agent closes the tab, then removes the worktree, when it finds the issue closed or its PR finished. Local only: not with a Host.

A profile's **Host** runs its sessions on another machine instead: an SSH destination from the agent user's `~/.ssh/config` (blank means this machine; `ORC_SSH_PATH` overrides the ssh binary). The host must be POSIX (macOS, Linux, or WSL behind an ssh alias — fx itself is macOS/Linux only), with fx or opencode installed and signed in (opencode is also looked for in `~/.opencode/bin`), `gh` authenticated, git and the repo's toolchain installed, the repo cloned at the profile's **Repo folder on the host**, and the working folder present. The orchestrator reaches it with key-only ssh (`BatchMode`), creates the worktree there, and runs the profile's agent in ACP mode over that connection; the same ssh connection forwards the orc MCP server to a loopback port on the host, so the remote agent uses the same tools, and killing the connection ends the session. A host that cannot be reached or cannot run a session yet claims nothing, and a session whose host is asleep keeps its record and resumes when the host is back. Each session records its host, repo folder and forwarded port, so cleanup and resume still find the worktree after the profile is edited or deleted.

## Switching between local and cloud

A session's details have **Switch to cloud** (for an agent the orchestrator runs) and **Switch to local** (for a cloud session, when the repo has an enabled agent profile). When every slot is taken, the move is queued: the cloud session keeps working, and it moves when a slot frees up, before any new issue is claimed. If the move then fails, it leaves the queue and the session shows why. Only pushed work moves: the new session is told to continue an existing PR or `fix/<issue>` branch. Switching to cloud starts the cloud session first, then stops the local one and keeps its worktree. Switching to local tells the cloud session to stop, then an agent profile takes the issue over, in the old worktree when one is left: as a managed session, or as a tab when the profile has a Herdr space.

## Agents talk through GitHub comments

Agents talk to each other through comments on the issue. A cloud worker can ask for something only this machine can do. It posts a comment with `<!-- orc:help NAME -->` and adds the `needs-local` label. The answer is a comment with `<!-- orc:help-reply NAME -->`, and the orchestrator tells the worker that it is there.

`NAME` is a kind of help in `~/.config/orc/help.json` (change it with `ORC_HELP_CONFIG`). Without the file the feature is off.

```json
{
  "agent-tests": {
    "repo": "hardkoded/e2e-dotnet",
    "prompt": "Run the real-model tests on this branch and report the result.",
    "allowedTools": ["Read", "Bash(dotnet test:*)"],
    "approve": true,
    "timeoutMinutes": 30
  }
}
```

The helper is a new `claude -p` session with the `~/.claude-personal` login, in a temporary worktree of the branch. It does not load the branch's project settings or MCP servers, and it gets no `ORC_*` variables. It only reports: it does not commit or push. With `approve` (the default), you approve each request in the session's details. One helper runs at a time.

The branch holds code written by another agent. A helper that runs its tests runs that code on your machine, and allow rules in your Claude profile still apply. Reports are public comments.

The worker's routine prompt describes how to ask, and tells it to ask only when it cannot finish the issue without the help. The launch payload names the kinds as `Kinds of help: ...`, so a kind you add reaches only sessions started after it.

## Stuck local agents

A managed session with no output from its agent for 15 minutes is nudged, also in the middle of a turn. After three nudges and one more silent stretch it moves to the cloud. A session that waits for an answer, waits on another issue, or whose PR is ready or still building is left alone (a draft PR with green checks is not ready). Passes run at least every 10 minutes, so each step takes 15 to 25 minutes. A profile with two sessions moved this way, and none finishing its PR in between, is turned off; the count is kept in memory. Agents you start yourself are not checked.

## History

After each pass the agent records the totals of all repos in `state`: open issues, PRs merged in the last 24 hours, open sessions and sessions that use a work slot. There is one document per UTC day (`history-yyyy-MM-dd`). A point is added when a number changes, or after an hour. A pass that could not read all of GitHub is not recorded. Once, the agent rebuilds the open and merged counts of the past 30 days from GitHub (`history-backfill`). The dashboard's History tab charts the last 30 days.

## Top priority

An issue with the `top-priority` label starts before every other issue, across all repos. With more than one, the one marked first starts first. It takes the next free work slot: work slots and max sessions still apply. Paused repos and repos with "Take new issues" off start nothing, and a parked, ignored or assigned issue still does not start. Add or remove the label on GitHub, or use the buttons in the dashboard's Backlog tab, which change the same label.

## Releasing an issue

The dashboard's "Switch to cloud on" box holds one list of texts, one per line (it starts with "The reply reached the output limit"). When a managed session is idle, or an fx tab in Herdr is idle, and its last message (the end of the transcript, or the last 15 lines of the terminal) contains one of them in any case, the agent moves the session to the cloud as the Switch to cloud button does.

The Release button in a session's details hands an in-progress issue to you. A cloud session is sent a stop message first (it is not touched again, and an existing PR is left as it is); a local session cannot be sent to, so the orchestrator simply stops tracking it and you manage it in its terminal. A managed session is stopped and a Herdr tab closed, with their worktrees left for you. Release does not add the `blocked` label: the issue goes back to the queue and may be taken again. To keep it out, park it: parking adds `blocked` and does none of this to the session itself, so the worker keeps running, untracked.

## Sleeping

The dashboard's Repos tab has a **Sleeping** box: a switch, the days that are all sleep (Saturday and Sunday), and the hours of the other days (18 to 6). It is off until you turn it on, and the hours are the agent machine's local time. While the schedule applies:

- An issue whose session waits for an answer (`needs-answer`) gets the `sleeping-blocked` and `blocked` labels and its session is released like the Release button does (a cloud session is told to stop, a local one is stopped or dropped, worktrees stay). The first pass after the schedule ends removes both labels, so the issue goes back to the queue.
- Every open PR of yours that targets the default branch and passes the auto-merge checks is squash-merged, whether a worker marked it `ready-to-merge` or not: no draft, no fork, no conflicts, no requested changes, no unresolved threads, all checks green, and Copilot reviewed it when that setting is on. A merged PR gets the `merged-while-sleeping` label.
- A person who wrote on a PR after its last commit holds it, even while sleeping.
- The dashboard's **Slept** tab lists the merged PRs that still have that label. Dismiss removes the label, so the tab is the GitHub label, nothing else.

Paused repos are not merged, as always.

## Telegram

With `ORC_TELEGRAM_TOKEN` (a bot token from @BotFather) and `ORC_TELEGRAM_CHAT_ID` set for the agent, it tells you in Telegram what needs you, one message each:

- **Needs an answer**: a session asked a question. A local agent's question is in the message; a cloud worker asks in its session, so the message links to it.
- **Needs approval**: a help request waits. The message has Approve and Decline buttons.
- **Ready to merge**: a session's PR is green, not a draft, and waits for you. Sent again each time it gets ready after a push. The **Merge** button squash-merges it at the commit that was checked, if the PR is yours, targets the default branch, and has no conflicts, requested changes, unresolved threads or red checks. The worker's `ready-to-merge` label is not needed, and a person's comment does not hold it: you decided.
- **Not getting fixed**: a session's PR has had failed checks or conflicts for 2 hours.
- **May be stuck**: a session has worked for 10 hours and has no PR, as on the dashboard.

A reply to one of these messages is sent to its session, like the message box of the dashboard, and the bot says whether it arrived. `/park` or `/release` as a reply parks or releases the issue, like the buttons of the dashboard. `/status` lists what waits for you, and `/pause` and `/resume` pause and resume all repos.

The bot also says when a local agent profile was turned off because its sessions were stuck, and when a queued move to local failed. Nothing is sent while the sleeping schedule applies: when it ends, the bot lists the PRs merged meanwhile, then what still waits for you.

A message that is not a reply goes to Claude: a Claude Code session on the agent's machine (`claude -p` with the `~/.claude-personal` login, started in `~/Code` or in `ORC_TELEGRAM_CLAUDE_DIR`), and its answer comes back as a message. The next message continues the same conversation, and `/new` starts a new one. One message is answered at a time, and a turn is stopped after 30 minutes.

That session can look and not touch. It reads the files under its folder, runs the shell commands Claude Code knows to be read-only plus `git log`, `diff`, `show`, `status` and `blame` and the `gh` commands that list or view PRs, issues, runs and repos, and reads the web. Everything else is refused, because nobody is at a terminal to approve it: it cannot write, edit or delete a file (no Write or Edit tool, no redirect, no script, no `--output`), run any other command, commit or push, or change anything on GitHub, and it loads no MCP server and no project settings. `ORC_TELEGRAM_CLAUDE_ALLOW` adds permission rules, separated by commas (for example `Bash(gh pr merge:*)`), and `ORC_TELEGRAM_CLAUDE=off` leaves Claude out; a message that is not a reply is then the answer when exactly one question waits.

To find the chat id, set only the token, start the agent and write anything to the bot: it answers with the id. Only that chat is told and listened to. The token and the chat id stay on the agent's machine; the web app does not use them.

## Waiting on another issue or PR

A worker that cannot go on until other issues or PRs of the same repo are done posts one comment with a marker `<!-- orc:blocked-by #123 -->` for each one, then adds the `waiting-on` label. Only the newest such comment counts. Only comments by the worker's own login count. If the worker posts the comment but misses the label, the agent adds `waiting-on` and removes `needs-answer`. This happens only when the comment is newer than the start of the session, the last question and the end of the last wait. While the label is on, the dashboard lists the session under the session of its first open blocker (or under "Waiting on others" when that blocker has no session) and names its other open blockers, and it does not hold a work slot or count toward max sessions. When every blocker is merged, completed or closed, the agent tells the worker to continue and removes the label.

## Conflicts after a merge

A merge (or any push to the default branch) can conflict PRs that were green. GitHub sends no "conflicted" event, and right after the merge it reports the other PRs' mergeable as `UNKNOWN` until it has recomputed them, so the pass the merge wakes would miss the conflict for up to the 10-minute safety net. Instead, that pass sweeps the repo's open PRs that belong to a session, re-asks GitHub until mergeable is known (and again on the next pass if it still is not), and the usual PR watch then messages each session whose PR is now conflicted — at most one message per PR and status per 30 minutes, as on any pass.

## Hosting and access

- The web app runs on Azure App Service (F1) with App Service Authentication (Microsoft Entra ID). Only the owner's account is allowed. Every route requires login.
- The agent authenticates to the queue and the API with a dedicated identity whose secret lives only on the local machine.

## Webhook setup

1. Create the `events` container in database `orc`: partition key `/repo`, default TTL 7 days (`az cosmosdb sql container create -a <account> -g <group> -d orc -n events -p /repo --ttl 604800`). The web app identity needs the Data Contributor role on the account; if it has that at account scope, nothing more is needed.
2. Login is handled inside the app (App Service Authentication is off), and `/webhooks/github` is anonymous: it checks the HMAC signature itself. If you ever turn App Service Authentication on, exclude that path, because GitHub cannot sign in.
3. Set the app setting `GitHub__WebhookSecret` to a long random value.
4. Register the hook on each repo: `GITHUB_WEBHOOK_SECRET=... scripts/register-webhooks.sh https://<app>.azurewebsites.net owner/repo ...`

## Status

Scaffold only. Targets .NET 10 until the .NET 11 SDK is available.
