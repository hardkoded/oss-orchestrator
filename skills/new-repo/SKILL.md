---
name: new-repo
description: Set up a new repo for the issue orchestrator - create it on GitHub, register the webhook, add it to the orchestrator and the cloud worker, and create its two cloud scheduled tasks (daily upstream changes, nightly consolidate). Use when the user says "/new-repo name [upstream owner/repo]", "add a repo to the orchestrator", or "onboard a repo".
---

# New orchestrated repo

Arguments: the repo name (`name` means `hardkoded/name`; `owner/name` is taken as given) and, optionally, the upstream repo it ports (`owner/repo`). Ask for the name if it is missing. No upstream means no reference repo and no upstream task: skip those parts.

Run from the `oss-orchestrator` repo: step 3 uses its script. Do the steps in order. Every step is safe to run again: check first, and skip what is already there. Report at the end what was done, skipped, and left for the user.

In this file `REPO` is `owner/name`, `NAME` is the name alone, and `UPSTREAM` is the upstream `owner/repo`.

## 1. GitHub repo and local clone

1. `gh repo view REPO --json name,isPrivate,defaultBranchRef`. If it does not exist, create it: `gh repo create REPO --public --add-readme --description "..."`. Public is the default; ask only if the user hinted otherwise.
2. Clone it next to the other repos, at `~/Code/hardkoded/NAME`, unless that folder already holds it. The orchestrator runs `gh` and `git` in that folder.
3. Squash merge must be allowed (the orchestrator merges with squash): `gh api repos/REPO --jq .allow_squash_merge`. If false: `gh api -X PATCH repos/REPO -F allow_squash_merge=true`.

## 2. Labels

With an upstream: `gh label create "Upstream change" --repo REPO --color 0955cc --force`. The upstream task fails to label its issues without it.

Create no other label. The orchestrator and its workers create theirs (`in-progress`, `needs-answer`, `waiting-on`, `ready-to-merge`, `blocked`, `top-priority`, ...) when they first need them.

## 3. Webhook

The hook URL is the same for every repo, so read it from one that has it:

```
gh api repos/hardkoded/makomatic/hooks --jq '.[].config.url'
```

Strip `/webhooks/github` to get the base URL, then:

```
GITHUB_WEBHOOK_SECRET=... scripts/register-webhooks.sh <base URL> REPO
```

The secret is not readable from GitHub or this repo. If `GITHUB_WEBHOOK_SECRET` is not set in the environment, do not guess or search for it: ask the user to run the command themselves with `!` and go on with the next steps. Never print the secret.

## 4. Orchestrator config

There is no command that adds a repo. The list lives in Cosmos: database `orc`, container `config`, item `config` (partition key `config`), array `repos`. You have no tool for it, so give the user this entry to add in the Azure portal's Data Explorer, with the folder as the agent's machine knows it:

```json
{ "repo": "REPO", "folder": "/home/<user>/Code/hardkoded/NAME", "paused": false, "auto": false, "ignored": [], "launched": {}, "cloud": {} }
```

Tell the user two things with it:

- The agent saves the whole config at the end of every pass, so an edit made while it runs can be overwritten. Stop the agent, edit, start it again.
- `auto: false` means nothing starts yet. They turn on "Take new issues" on the dashboard's Repos tab when the repo is ready.

## 5. Cloud worker (`orc-issue-worker`)

Cloud workers run from one scheduled task, `trig_01RwJHyFQQigx4yDhVwN7Q93` (the id is fixed in `src/OssOrchestrator.Agent/Cloud.cs`). It clones every orchestrated repo and its reference repo, and its prompt names them. A repo missing there cannot be worked on in the cloud.

Load the tool with `ToolSearch select:RemoteTrigger`, then `{action: "get", trigger_id: "trig_01RwJHyFQQigx4yDhVwN7Q93"}`. Three changes:

1. `job_config.ccr.session_context.sources`: add `{"git_repository": {"url": "https://github.com/REPO"}}`, and the same for `UPSTREAM`.
2. Prompt, first paragraph: add `REPO` to the orchestrated repos and `UPSTREAM` to the reference repos, and fix both counts ("The eight orchestrated repos", "the six reference repos").
3. Prompt, "Reference repo" paragraph: add `NAME uses UPSTREAM`.

Change nothing else in the prompt. Show the user the three changes and ask before updating: this task is what every cloud worker runs.

Update with `{action: "update", trigger_id: ..., body: {"job_config": {"ccr": <the ccr object from get, with the changes>}}}`. Send the whole `ccr` object, not only the changed parts, and keep every field you did not change as it came. Then `get` again and check: the new repos are in `sources`, the prompt differs only in the three places, and `environment_id`, `model` and `allowed_tools` are as before. If anything else changed, tell the user at once.

## 6. Upstream task (daily)

Skip without an upstream. One task per repo reads the upstream's new commits each morning and opens issues labeled `Upstream change`, which the orchestrator then picks up.

`{action: "list"}` first, and again with `cursor` while the answer has a `next_cursor`: the list comes in pages. If a task whose source is `https://github.com/REPO` already has an upstream prompt, skip. Otherwise create one. The request shape (`product_surface`, the `events` entry with a new lowercase v4 `uuid` and `"role": "user"`) is in the `schedule` skill: load it if you do not have it in context.

- `name`: `<Upstream project> upstream changes`, for example `Defuddle upstream changes`.
- `cron_expression`: `CRON_TZ=America/Buenos_Aires M 9 * * *`. Pick a minute `M` at least 5 minutes from every other upstream task. Some of them have no `CRON_TZ` and run at hour 12 UTC, which is the same hour: count those too.
- `environment_id`, `allowed_tools`: copy from an existing upstream task (`Defuddle upstream changes`). Set no model, as they do.
- `sources`: only `https://github.com/REPO`. The upstream is read from the web.
- `clear_mcp_connections: true`. The task needs GitHub only, and it reads commits written by strangers, so it gets no mail, calendar or other connector.
- Prompt, with `UPSTREAM` replaced:

```
You are going to see the commits in https://github.com/UPSTREAM since the last day we created an issue. This is supposed to run every 24 hours but it would have got stuck so we need to be sure.
Evaluate if we need those changes in our repo.
Create an issue pointing to the issue. Don't explain much the implementation agent will evaluate that.

Create one issue for feature you find. Don't create issues for things we don't need to work on.
Label the issue with the label "Upstream change"

# Consolidate if related

If you see that many issues are related to the same topic, create only one issue mentioning all the upstream issues in the body
```

Add a line to the prompt only for something the user said about this repo, such as what to ignore upstream or "we also want docs ideas so create issues when docs changes".

## 7. Consolidate task (nightly)

One task per repo, named `<Repo Name> Consolidate`, runs at night and merges open issues nobody has started into one issue when a single PR would solve them together. It touches issues only: no PRs, no code.

In the list from step 6, find the tasks whose name ends in `Consolidate`. If one has `https://github.com/REPO` as its source, skip. Otherwise create one:

- `name`: the repo name in title case with spaces, then `Consolidate`: `temml-dotnet` is `Temml Dotnet Consolidate`, `vercel-ai-sdk-dotnet` is `Vercel AI SDK Dotnet Consolidate`.
- `cron_expression`: `CRON_TZ=America/Sao_Paulo M H * * *`. The existing ones run 7 minutes apart from 2:00 (`0 2`, `7 2`, ... `49 2`). Take the slot 7 minutes after the latest one (after `49 2` comes `56 2`, then `3 3`).
- `environment_id`, `allowed_tools`: copy from an existing `Consolidate` task. `model`: `claude-sonnet-5-6`, as they have.
- `sources`: only `https://github.com/REPO`.
- `clear_mcp_connections: true`: the existing ones have no connectors.
- Prompt: the text below with `REPO` replaced. All the existing tasks share it word for word. If theirs now differs from this text, use theirs and tell the user this file is out of date.

```
You are going to look at the open issues in https://github.com/REPO and consolidate the ones we have not worked on yet.

An implementation agent takes one issue at a time and opens one PR for it. When several open issues are about the same topic, or would change the same files, we want a single issue so they are done together in one PR.

# Which issues to look at

Only issues nobody has started. Ignore an issue, and never change it, if any of these is true:
- It has one of these labels: in-progress, needs-answer, waiting-on, needs-local, blocked.
- It has an assignee.
- An open or merged PR references it or closes it.

Check this with gh (gh issue list, gh issue view, gh pr list). Read the code when you need it to tell which files an issue would touch.

# What to consolidate

Group issues only when one PR would naturally solve them together: same feature, same bug, same upstream change, or changes to the same files that would conflict if done apart. Being in the same broad area is not enough. Do not build a group so big that its PR would be hard to review. When in doubt, leave the issues alone.

# How to consolidate a group

1. Read every issue of the group again. If one now has the in-progress label, an assignee or a PR, leave the whole group as it is.
2. Create one new issue for the group. Its body covers everything the old issues ask for and mentions all the upstream issues, PRs and commits they pointed to, with their links. Don't explain much, the implementation agent will evaluate that. List the issues it replaces (#number).
3. Give the new issue the labels the old ones had (for example "Upstream change", "top-priority").
4. Close all the old issues of the group as duplicates of the new one, each with the comment "Consolidated into #N".

Issues opened by someone who is not hardkoded: do not close them. Mention them in the new issue and leave a comment on them that points to it.

# Rules

- Do not open PRs and do not change code.
- Do not consolidate again an issue that an earlier run created, unless new issues about the same topic appeared. In that case create a new issue for all of them and close the old ones, as above.
- If there is nothing to consolidate, do nothing.
- Finish with a short list of what you consolidated: the new issue and the ones closed into it.
```

## 8. Report

For each step: done, skipped because it was already there, or waiting for the user. Give the claude.ai link and the next run time of each task you created, as the create call returned them. Name what is left for the user: the webhook command if the secret was missing, the config entry of step 4, and "Take new issues" on the dashboard.
