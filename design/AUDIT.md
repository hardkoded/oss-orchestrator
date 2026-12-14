# Dashboard UX audit

Date: 26 November 2026. Live site, signed in. Desktop 1440 px, phone 390 px, light and dark.
Mockups: `redesign.html` (open it in a browser).

## The main problem

The page lists data. It does not tell you what to do.

At the time of the audit there were 15 sessions:

| State | Sessions | Who must act | In the top numbers today |
|---|---|---|---|
| Needs your answer | 7 | You | No |
| PR ready | 1 | You | Inside "waiting" |
| Checks running | 4 | Nobody | Inside "waiting" |
| Fixing a conflict | 2 | Agent | Inside "running" |
| Writing code (no PR for 15 hours) | 1 | Check it | Inside "running" |

"Running 3" plus "waiting 5" is 8. The other 7 sessions need you, and no number shows them.
The table does not sort by state, so these rows are mixed with the others.

## Bugs (fix these with any design)

1. **Issue counts are wrong.** The tab shows 30 open issues for vercel-ai-sdk-dotnet. GitHub has 141.
   Cause: `--limit 30` in `GitHub.OpenIssuesAsync`. The planner also sees only these 30.
2. **Empty title.** Session #751 has no title. Same cause: the issue is not in the list of 30.
3. **Times are in UTC.** The page showed 12:05 when your time was 09:05. `ToLocalTime()` runs on the server.
4. **Ignore has no undo.** No button restores an ignored issue. The Restore button needs a session
   without a cloud URL, and every session has one.
5. **Wrong confirm text.** Block says it ends the session. The cloud session keeps running.
6. **Commands can be slow.** Only "Refresh now" and GitHub events wake the agent. Pause can wait up to 10 minutes.
7. **Pause is invisible.** The main page does not show that a repo is paused. "Pause all" and "Resume all" always look the same.

## Usability

- **Three meanings of "blocked":** a session that needs an answer, an issue you parked, and the "Blocked by" column.
  Use "Needs answer", "Parked" and "Waiting on #n".
- **Columns with no information:** "Blocked by" was empty in all 15 rows. "Cloud" said "View session" in all rows.
  "PR status: pending" appeared when there was no PR.
- **"cloud session" is a place, not a state.** Say "Writing code".
- **The main action is weak.** Answering needs a small "View session" link. Block, a destructive action,
  is a button on all 15 rows.
- **Long pages.** Desktop: 3,501 px. Phone: 12,352 px (about 15 screens).
- **Phone overflow.** The open issues table is 593 px wide inside a 364 px box.
- **No search or filter** in the backlog.
- **Feedback looks like a warning.** "Queued: ..." uses the yellow warning banner and raw command names.
- **Activity is noise.** Raw command names and your email on every row. The newest entry was 3 days old.
- **Settings:** "Auto on" (state) sits next to "Auto off" (button). Use a switch.

## Accessibility and visual design

- 15 buttons are all named "Block". A screen reader cannot tell them apart.
- No live region announces results.
- The page reloads every 15 seconds. This loses keyboard focus and text selection.
- Table links use the browser default color, not the app color. This is clearest in dark mode.
- Six number boxes in a grid of four leave a gap. All six have the same weight.

## What works

Plain HTML, fast, light and dark themes, a stale-agent warning, a confirm step on Block.

## Suggested order

1. **Bugs 1 to 7.** Small. No design change.
2. **Design A (Inbox).** Web only. The state document already has the data.
3. **Inline answers.** Needs the agent and the worker brief: the worker also posts its question where the agent
   can read it, and a new `answer` command sends your reply to the session. The agent can already send
   messages to a session. The README mentions "answer", but no such command exists yet.

## Mockup limits

- The question and options under "phase 2" are example text.
- "Next in line" is a sample.
- The backlog holds a sample of the 167 open issues.
- "Checked 20 s ago", the activity list, and the buttons are not live.
- "No PR after N hours" is a new rule (more than 10 hours). Change the number if you want.
