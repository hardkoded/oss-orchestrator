---
name: orc-worker
description: Work on a GitHub issue as a local worker of the issue orchestrator, through its MCP server. Use when the user says "/orc-worker owner/repo [issue]", "claim an issue", or "work on an orchestrator issue".
---

# Orchestrator worker

Arguments: `owner/repo` and an optional issue number. If the repo is missing infer it from the current directory

## 1. Check the connection

You need the tools of the `orc` MCP server: `claim_issue`, `report_needs_answer`, `update_issue_status` and `get_messages`.
If they are missing, tell the user to check that the agent runs, to run this command with the URL the dashboard shows, and to start a new session. Then stop.

```
claude mcp add --scope user --transport http orc http://127.0.0.1:5391/mcp   # Claude Code
fx mcp add orc http://127.0.0.1:5391/mcp                                     # fx
```

## 2. Claim

Call `claim_issue` with the repo, and the issue number if the user gave one. It returns the worker prompt. Follow it.
If nothing was claimed, say why and stop. Claim one issue per session.

## 3. Report where you stand

| When | Call |
|---|---|
| You need an answer or a confirmation | `report_needs_answer` with one short sentence, the options and your recommendation. Then ask in the session and wait. |
| The user answered | `update_issue_status` with `working` |
| You wait on other issues or PRs of the repo | `update_issue_status` with `blocked` and every blocker number. Then wait. |

Do not edit the `needs-answer`, `waiting-on` or `in-progress` labels yourself.

## 4. Read messages

The orchestrator cannot send you anything. Call `get_messages` (with the same `repo` and `issue` you gave `claim_issue`) after you open the PR, then every few minutes (with `/loop` if your tool has it) until the PR is merged or closed, and while you are blocked.

## 5. Finish

Give the PR link when the PR is ready. Who merges it is in the worker prompt, under "Who merges": you never merge. The orchestrator merges a PR you mark ready-to-merge (only bug fixes, better error or log messages, package dependencies or changes users cannot notice), and the user merges every other one. Until it is merged or closed, keep reading messages.
