# Remote managed local agents — dump for a blogpost

> Purpose: everything another agent (or human) needs to write a blogpost about how
> oss-orchestrator learned to run its managed local agents on a second machine.
> Written from the implementer's notes, live probes, and git/tool history, Dec 2026.
> Repo: `hardkoded/oss-orchestrator` (.NET 10, C#). ACP server: `fx acp` on the remote host.
> Companion: `docs/acp-managed-local-agents.md` (the original single-host ACP work).

## TL;DR

A managed local agent profile (dashboard Agents tab) used to run `fx acp` as a subprocess of the
orchestrator agent, on the same machine, in a worktree created from the local clone. It now has an
optional **Host** (an SSH destination from the agent user's `~/.ssh/config`): the orchestrator creates
the worktree on that POSIX host over ssh, spawns `fx acp` there over the same ssh connection, and
forwards the loopback-only orc MCP server back to the host with `ssh -R`, so the remote worker uses
the same `claim_issue` / `get_messages` tools. Target machine in the first live run: a Windows box
(`winbox`, LAN) whose WSL Ubuntu 24.04 distro runs fx; SSH reaches it as `winbox-wsl` via ProxyJump.
Result verified live: profile on `winbox-wsl` claimed `hardkoded/e2e-dotnet#3166`, worktree
`~/worktrees/e2e-dotnet-3166` on branch `fix/3166` created in WSL, `fx acp` running there with its
MCP traffic forwarded to the agent on the Mac.

## The question

"Launch another agent with local agents on another computer." Two different features share the name
in this repo, and they landed differently:

- **Hand-started local agents** (`/orc-worker` in your own terminal): the agent hosts an MCP server
  at `http://127.0.0.1:5391/mcp`. It only listens on loopback by design — no auth, and
  `McpServer.StartAsync` throws on any non-loopback URL
  (`src/OssOrchestrator.Agent/McpServer.cs`). On a second machine this works today with an SSH
  tunnel (`ssh -N -L 5391:127.0.0.1:5391 <agent-machine>` from the other computer, then register
  `http://127.0.0.1:5391/mcp` locally). No code change.
- **Managed local agents** (Agents tab profiles, `fx acp`): single-host by construction. This is
  what got the remote-host feature.

## Where "this machine" was baked in

| Assumption | Where | Why it breaks remotely |
|---|---|---|
| `fx acp` is a local `Process`, cwd = worktree | `AcpClient.Start`, called only from `ManagedAgents.StartClient` | Nothing spawns remotely |
| Kill = kill local process tree | `AcpClient.DisposeAsync` | Local ssh death must end the remote fx (via stdin EOF) |
| Worktree git ops run in the local clone | `GitWorktree.Add/RemoveAsync(folder, …)` | `git worktree add <remote path>` from the local clone is meaningless |
| Resume checks `Directory.Exists(worktree)` | `ManagedAgents.ResumeAsync` | Remote path checked on the wrong disk |
| Worker prompt names the local clone folder | `LocalWork.Prompt` substitutes `{{folder}}` = `repo.Folder` | Remote worker gets the orchestrator's path |
| MCP URL is loopback of the fx machine | `AcpClient.NewSessionAsync` | Remote fx would dial its own loopback, not the agent |
| Cleanup removes the worktree via the local clone | `Program.EndLocalSessionAsync` | Remote worktree needs the remote clone + host |
| `RepoPaths.Normalize` rewrites a stored path | `RepoPaths`, `GitWorktree`, `ResumeAsync` | It maps `C:\Source\…` → `~/Code/…` when that exists locally; applied to a remote path it corrupts it |

What did **not** need to change: claims and `gh` label operations already run orchestrator-side
against the local clone; everything above `AcpClient.Start` (prompts, steering, live profile edits,
transcripts, `session/resume`) is transport-agnostic stdio — `AcpClient` already took a
`StreamReader`/`StreamWriter`. Run two full `OssOrchestrator.Agent` processes against one Cosmos DB
was ruled out: there is no leader election/lease, and the claim lock is an in-process semaphore, so
two agents would race passes, commands, and cloud launches.

## Decisions

### SSH to the host, not a runner daemon, not MCP-over-Tailscale

- **Chosen:** ssh (the agent user's `~/.ssh/config` alias, key auth, `BatchMode=yes` so a missing
  key fails fast instead of hanging a pass on a password prompt). `ORC_SSH_PATH` overrides the
  binary, mirroring `ORC_FX_PATH`.
- Rejected: binding the MCP server to a LAN/Tailscale IP + token auth (changes the deliberate
  loopback-no-auth posture in `McpServer`; bigger surgery than ssh).
- Rejected: a host-runner daemon on the remote (cleanest lifecycle, but a new always-on process,
  deployment, and its own auth — overkill when ssh exists).

### How fx gets to a Windows box: sshd inside WSL, reached by ProxyJump

fx is macOS/Linux only (installation docs, v0.0.20: "fx runs on macOS and Linux"), so on the
Windows target fx lives in WSL2 Ubuntu. Two routes were evaluated:

| | A: `ssh winbox` → cmd.exe → `wsl.exe` → bash → fx | B: ProxyJump `winbox` → sshd inside WSL ✅ |
|---|---|---|
| Quoting | Three layers (local → cmd → bash); probes broke on pipes, `>>`, unquoted PATH spaces | One layer (bash) |
| Stdio | Surprisingly clean in spike (see below) | Plain sshd pipes |
| MCP `-R` listener | Lands on Windows loopback; WSL fx reaching it needs mirrored networking | Lands in WSL beside fx — deterministic |
| Code impact | C# would build cmd/wsl command strings | C# sees an ordinary POSIX ssh host; **zero Windows-specific code** |

Route B setup that resulted (Mac `~/.ssh/config`):

```
Host winbox-wsl
    HostName localhost
    Port 2222
    User mabl-mobl
    ProxyJump winbox
    IdentityFile ~/.ssh/id_winbox
    IdentitiesOnly yes
```

Port 2222 because WSL sshd on 22 would collide with Windows' own sshd via localhost forwarding.
All Windows-ness lives in ssh config + WSL setup; the C# side is POSIX-only in v1.

### Per-session `-R` forward with a stored port (not a shared tunnel)

Each session's ssh process carries `-R 127.0.0.1:<port>:127.0.0.1:<orchestrator MCP port>`, and the
session's MCP URL is `http://127.0.0.1:<port>/mcp` on the host. Ports are allocated from 15391
upward, skipping ports of live sessions on that host, and stored on the session record
(`CloudDoc.McpPort`) so resume reuses the same port the saved fx session was created with.
`-o ExitOnForwardFailure=yes` makes a busy remote port fail the launch (with rollback) instead of
silently stranding the worker without orc tools. The rejected alternative — one shared
`ssh -N -R` tunnel per host — needs a refcounted, watchdog-restarted tunnel process; its only
advantage (a constant port) is covered by the stored port. Lifetime win: the forward dies with the
ACP connection, and one session's death can't strand another's tools.

Additionally, `AcpClient.ResumeSessionAsync` now re-sends `mcpServers` on resume (ACP allows it;
fx docs say profile MCP servers can be set "when creating, loading, or resuming"), with the
existing fallback to a plain resume if fx rejects the entry.

### Sleeping host: keep the session, retry next pass

A stopped WSL distro refuses the jump fast: ssh exits (255), ACP stdio hits EOF, and `AcpClient`'s
read loop already faults pending requests immediately (`IOException "the ACP connection ended"`).
Resume classifies failures: transport EOF/timeout, or preflight `test -d` exit 255 → keep the
session record, log one line per pass, retry; a JSON-RPC error from fx (it answered but rejected
the resume) → forget the session, keep the worktree, exactly as local behavior always did.

### v1 scope

POSIX hosts only (macOS/Linux/WSL). Profile folders on a remote host must be absolute POSIX paths
(start `/`, no backslashes). A Windows-native host is out of scope: there is no Windows fx to spawn.

## Code changes

New file:

- `src/OssOrchestrator.Agent/HostRunner.cs` — `HostTarget` (host + on-host repo folder; blank host =
  this machine): `FromProfile` / `FromDoc` factories, `JoinPath` with the target's separators,
  `Describe` (`host:path` for logs), POSIX `Quote`, `RunAsync` (local process or
  `ssh host "cd '<cwd>' && '<exe>' '<args>'…"`), `ExistsAsync` returning `(exists, reachable)`
  (exit 255 = unreachable), and `PreflightAsync` (one ssh call: `fx` on PATH after adding
  `~/.local/bin`, working folder present, repo folder is a clone). Remote paths are never
  `RepoPaths.Normalize`d.

`AcpClient.cs`:

- `Start` refactored onto a private `StartProcess(command, args, workingDirectory, errorPrefix, …)`.
- New `StartSsh(sshCommand, host, fxArgs, worktree, forwardSpec, …)` and pure, tested builders
  `SshArgs` / `RemoteCommand`. Remote command:
  `export PATH="$HOME/.local/bin:$PATH"; cd '<worktree>'; exec fx 'acp' '--model' …`
  (fx installs to `~/.local/bin`, which a non-login ssh shell does not have on PATH; every value is
  single-quoted). Local process cwd for ssh is the agent user's home.
- `ResumeSessionAsync(sessionId, cwd, ct, mcpUrl = null)`: offers `mcpServers` again, falls back
  to plain resume on `AcpException` (same pattern as `NewSessionAsync`).

`GitWorktree.cs`: `AddAsync`/`RemoveAsync` take a `HostTarget` instead of a folder string; new
`PathOnHost` joins with target separators. Local behavior unchanged (including the
`Directory.Delete` fallback); remote fallback is `rm -rf <path>` when `git worktree remove` fails.
Callers' "already exists" / "folder does not exist" errors now read through
`target.Describe(...)`, and unreachable-during-add is its own error.

`LocalWork.cs`: `Prompt(repo, issue, worktree, folder = null)` — `{{folder}}` and the worktree
sentence use the folder as the worker's machine knows it (the on-host clone for remote profiles).

`DbStore.cs` / `Cloud.cs` / web mirrors (`OrcDb.cs`):

- `AgentProfileDoc`: new `Host` (SSH destination, blank = this machine) and `RepoFolder` (clone on
  the host). Mirrored in agent + web projects, as before.
- `CloudDoc`: snapshots `Host`, `RepoFolder`, `McpPort` at launch, so resume/cleanup work after
  the profile is edited or deleted (the worktree path was already snapshotted this way).
- `SessionStatus` (both mirrors): new `Host`, shown as a chip on the dashboard session card.

`ManagedAgents.cs`:

- `LaunchAsync`: resolves the target, reads live sessions for port allocation, runs remote
  preflight **before** claiming (a host that can't run a session yet claims nothing; the next pass
  retries), allocates the forwarded port, snapshots host/folder/port on the claim, creates the
  worktree on the target, starts the client via `StartClient`, and prompts with the on-host folder.
  Rollback paths route through the same target.
- `ResumeAsync`: target from the session snapshot; on-host existence check with the
  unreachable-vs-missing distinction above; transport failures on a remote resume keep the record
  (see Decisions); allocates and persists a port only if the doc has none (older sessions).
- `StartClient(profile, key, worktree, target, remotePort)` returns the client plus the
  session-effective MCP URL (local: the agent's own; remote: the forwarded loopback URL, or null
  when the agent's MCP server didn't start — same degradation as local).
- Pure helpers: `NextFreePort` (≥15391, skipping used), `RemoteMcpUrl` (preserves a custom MCP
  path from `ORC_MCP_URL`), `ForwardSpec`. `Clone` copies the new fields; `ApplyChangesAsync`
  treats host/repo-folder changes as next-session-only, like `Pwd`/`Repo`.
- `SaveMcpPortAsync`, sibling of `SaveAcpSessionIdAsync`.

`Program.cs`: `EndLocalSessionAsync` removes the worktree through the session's snapshot target
(and logs "could not reach … left there for you" instead of a fake success when the host is gone);
state publishing maps `Host` into `SessionStatus`.

Web (`OrcDb.cs`, `Index.cshtml(.cs)`):

- Profile form gains **Host** and **Repo folder on the host** inputs; the Agents pane text explains
  the second-machine prerequisites; handler binds `host`/`repofolder`; save message names the host.
- `AgentProfileDoc.Validate` (web copy): host must match `[A-Za-z0-9._@-]` (≤253 chars;
  `user@host` allowed); with a host set, repo folder required and both folders must be
  absolute POSIX paths; without a host, the previous fully-qualified checks (plus repo folder if
  given).

Dashboard auto-refresh bug fix (`wwwroot/site.js`), found live when the first profile was typed:

- The page replaces `#app` every 15s. The pre-existing guards (skip while an `input, select` was
  touched in the last 30s; never replace a dirty `input[data-cmd]`) did not cover `.agentform`
  fields, so a pause of >30s mid-form let the refresh discard the inputs.
- Fix: `refresh()` returns immediately when `route().view === "agents"` (the Agents tab stays put),
  and the dirty-check in `load()` now also bails on any dirty `.agentform` input/select/checkbox —
  covering the case where the form is dirty but the user just switched tabs.
  The redeploy was confirmed live by fetching `/site.js` and finding `dirtyAgentForm`. `node --check` clean.

`README.md`: remote-host paragraph in "Agents the orchestrator runs itself" (prerequisites,
`ORC_SSH_PATH`, forward/lifetime semantics, sweep-up behavior).

## Environment work (the Windows box, `winbox`)

Probed read-only over ssh before touching anything; the box is Windows 11 (build 10.0.26300) on the
LAN, default SSH shell **cmd.exe**, git + gh on the Windows side, repos at `C:\Source\hardkoded\…`
(the reason `RepoPaths.Normalize` exists), username `Mabl-Mobl`.

WSL first attempt was the pre-existing **Ubuntu 22.04** distro (systemd as PID 1, stopped):
git present; no fx/gh/dotnet; home `mabl` (note: different username from Windows). There, fx
0.0.20 was installed, sshd was installed and the 2222 drop-in written — but the service was never
restarted after the drop-in (apt auto-started it pre-drop-in, `systemctl enable --now` was then a
no-op), so it kept listening on 22. Also on 22.04 the .NET 10 SDK needed Microsoft's feed by hand.

The user then installed a fresh distro, **Ubuntu-24.04** (24.04.5 LTS), and that became the target:

- `wsl --set-default Ubuntu-24.04` (the 22.04 distro left intact, stopped).
- New distro's user is `mabl-mobl` — paths/alias accordingly (`/home/mabl-mobl/…`).
- Preinstalled there before we touched it: fx 0.0.20 in `~/.local/bin`, **dotnet 10.0.115**
  (`/usr/bin/dotnet`; the repo's `global.json` pins `10.0.100` + `rollForward: latestMajor`).
- Installed/done there: `fx login` (interactive, user), `openssh-server` + `gh` (apt, sudo),
  `Port 2222` drop-in + `systemctl enable --now ssh` + one explicit restart, `gh auth login`
  (account `kblok`) + `gh auth setup-git`, clone of `hardkoded/e2e-dotnet` to
  `~/Code/hardkoded/e2e-dotnet` (fresh clone in the WSL filesystem rather than working on
  `/mnt/c/Source/…` — 9p mounts are slow for dotnet builds), `~/worktrees` created.
- This Mac's `~/.ssh/id_winbox.pub` added to the distro's `~/.ssh/authorized_keys`; the resulting
  `winbox-wsl` alias (above) added to this Mac's `~/.ssh/config`; host key for `[localhost]:2222`
  accepted once (`StrictHostKeyChecking=accept-new`) — and the *old* distro's key for the same
  `[localhost]:2222` name removed from `known_hosts` with `ssh-keygen -R` when the default distro
  changed, or verification fails against the new sshd.
- Distro lifecycle: WSL distros idle-stop. The spike kept it awake; for always-on use the
  documented recommendation is a Windows logon scheduled task running
  `wsl -d Ubuntu-24.04 sleep infinity`. Without it the implemented retry-next-pass semantics cover
  the asleep case.

Quoting-layer scars from probing via `ssh winbox` (cmd.exe): bare `|` / `>` / `>>` and unquoted
`$PATH` expansions (Windows PATH contains `Program Files (x86)` with spaces/parens) break the
command before WSL sees it. Workarounds that worked: keep the whole bash snippet double-quoted for
cmd, avoid pipes/redirections/`$(…)` in probes, pass secrets as base64 argv (`echo <b64> | base64 -d
| tee -a ~/.ssh/authorized_keys` — `cat >> file` over stdin was eaten somewhere in cmd/wsl
plumbing), and use full binary paths (`/home/mabl-mobl/.local/bin/fx`) instead of PATH games.

## Spike sequence (all live, before relying on the feature)

Probe script: `/tmp/orc-wsl-spike.py` (throwaway; spawns the exact ssh command `StartSsh` builds,
speaks ACP over it: `initialize` → `session/new` (cwd = the WSL clone, `mcpServers` = forwarded
loopback URL) → one `session/prompt` → `session/close` → SIGKILL the local ssh process group →
orphan check over a fresh ssh).

1. **Route A stdio** (`ssh winbox` → cmd → `wsl.exe -d Ubuntu -- fx acp`): byte-clean JSON-RPC;
   the only error was fx-not-signed-in in that distro. So wsl.exe does not mangle Linux-process
   stdout — the concern was unfounded; the forward direction was the real killer (next).
2. **Route A forward, directional test**: with `ssh -N -R 15391:127.0.0.1:5391 winbox` running from
   the Mac, `curl http://127.0.0.1:15391/mcp` from Windows returned the agent's real
   `405 Method Not Allowed` (Kestrel, `Allow: POST`), but from inside WSL it was `HTTP=000`
   (unreachable): no mirrored networking, WSL loopback ≠ Windows loopback. Route A dead for MCP;
   Route B chosen.
3. **First Route B attempt**: `Host key verification failed` — BatchMode + unknown WSL sshd key.
   One `accept-new` connection fixed it (and is now in `known_hosts` as `[localhost]:2222`).
4. **Port-config trap**: sshd `enabled`+`active` but listening on 22 (never restarted after the
   drop-in). `ss -ltn` inside WSL is the ground truth; the jump then closed with
   `Connection closed by UNKNOWN port 65535` while nothing listened on 2222.
5. **Full spike on Ubuntu-24.04 via `winbox-wsl`** (after fx login there): `initialize` OK with
   steering advertised; `session/new` OK; a prompt instructing exactly one `claim_issue` call with
   repo `hardkoded/e2e-dotnet` and issue `999999999` produced a real `mcp_orc_claim_issue`
   tool call through the forward and the agent's genuine rejection ("…is not free: it is closed,
   paused, ignored, assigned, parked, in progress…") — proving Mac-agent MCP ↔ WSL fx connectivity
   with zero side effects (nothing claimed); `session/close` OK; after SIGKILL to the local ssh
   process group, `pgrep -af 'fx acp'` on the host found no orphan (only the probe's own shell
   matched its pattern string).
6. The same spike had already passed once against the 22.04 distro before the switch; re-run
   unchanged (paths updated) against 24.04.

## Going live

- **Agent restart matters:** the running agent process had the old binary loaded; a profile with
  Host set would be silently treated as local by the old build (unknown fields ignored on
  deserialize). The agent was restarted on the Mac (new PID, MCP re-listening on 5391 seconds
  later — startup does Cosmos/feed before MCP, so a bare `lsof` in that window looks alarming).
- **Web deploy is manual** (no GitHub Actions in this repo): `dotnet publish -c Release` →
  `zip` → `az webapp deployment source config-zip` to `app-oss-orch-56aie` in
  `rg-oss-orchestrator` (Azure App Service, `DOTNETCORE|10.0`). Two deploys happened: the
  remote-profile fields, then the `site.js` autoupdate fix. Both `RuntimeSuccessful`; verified by
  `curl` (302 to Entra login, as expected) and by fetching `/site.js` from the deployed site.
- **First real profile** (dashboard-created): Host `winbox-wsl`, working folder
  `/home/mabl-mobl/worktrees`, repo folder `/home/mabl-mobl/Code/hardkoded/e2e-dotnet`, repo
  `hardkoded/e2e-dotnet`. Verified from outside the dashboard: worktree
  `~/worktrees/e2e-dotnet-3166` on `fix/3166` in the WSL clone, `fx acp --model muse-ember-1.1
  --permission-mode full-access` running in WSL, and on the Mac the agent's ssh process carrying
  `-R 127.0.0.1:15391:127.0.0.1:5391` with the exact remote command. The worker then proceeds as
  any managed session: implements in WSL, opens the PR with WSL-side `gh`, polls `get_messages`
  through the forward; the orchestrator removes the remote worktree when the PR finishes.

## Verification

- `dotnet test OssOrchestrator.slnx`: **213 passed, 0 failed**, including new tests:
  profile validation for remote hosts (charset, POSIX-folder rule, `user@host` accepted,
  Windows-path and missing-repo-folder rejected, trimming); `AcpClient.SshArgs` (forward present,
  BatchMode/ExitOnForwardFailure, remote command quoting incl. spaces in paths, no `-R` when the
  MCP server is down); `HostTarget.Quote`; `NextFreePort`, `RemoteMcpUrl` (incl. custom MCP
  path), `ForwardSpec`; `GitWorktree.PathOnHost` slash-joining and `FromProfile`/`FromDoc`/
  `Describe` semantics; `LocalWork.Prompt` folder override; the pre-existing worktree
  create/remove integration test re-pointed at `HostTarget`.
- `node --check wwwroot/site.js` clean.
- Live spike (above) on both WSL distros; live managed launch (#3166) with out-of-band checks on
  both machines.
- Not tested live: resume-with-`mcpServers` against a real fx restart (the code path exists with
  fallback; fx docs describe the parameter, and port reuse makes it belt-and-braces either way);
  host falling asleep mid-session (covered by design + classification code, not by an observed run);
  cleanup of a remote worktree after PR finish (first such cleanup will be #3166's).

## Left open / follow-ups

- Changes from this work were deployed (web) and the agent restarted from the working tree, but
  **not committed** at dump time — the tree also carries unrelated pre-existing edits
  (`skills/orc-worker/SKILL.md`, `design/`) that were left untouched.
- The old Ubuntu 22.04 distro still exists on `winbox` with its own fx/sshd(2222)/clone and is no
  longer default; unregister it (`wsl --unregister Ubuntu`) only deliberately — it's the spare.
  Two distros both defining sshd on 2222 is fine while only the default is expected to answer
  localhost forwarding, but it's a confusion worth removing eventually.
- Optional: the logon keepalive task (`wsl -d Ubuntu-24.04 sleep infinity`) so the distro doesn't
  idle-stop; without it, passes log one retry line each until it's woken.
- A per-profile remote fx path was considered and not built: the remote command prepends
  `~/.local/bin` to PATH, which covers the standard installer location.
- Windows-native hosts, and hosts whose SSH user shell isn't POSIX, remain out of scope for v1;
  the natural extension is a per-host shell/quote strategy behind `HostTarget`, which is where
  all the remote-command construction already lives.
