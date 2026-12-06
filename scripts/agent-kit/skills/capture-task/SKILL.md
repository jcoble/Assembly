---
name: capture-task
description: >-
  Capture or materially update a standalone deliverable in Jesse's Notion Command Center.
  Use when the user asks to record or defer work, a genuinely new standalone deliverable or
  out-of-scope bug must not be lost, durable task scope/acceptance/blockers change, or the
  user gives a multi-item TODO dump.
---

# capture-task

Preserve durable, independently trackable work in Jesse's Notion Command Center without turning Notion into an implementation activity log.

**Core rule:** every task has an exact `[TSK-XXXX] - <Title>` prefix, `"Status": "To Do"` (never `"Todo"`), a linked `Project`, and a full structured body — never a bare one-liner.

## When to invoke

Invoke only when at least one is true:

- The user asks to add, capture, record, or defer a TODO.
- A genuinely new standalone deliverable is not covered by the active task.
- An out-of-scope bug or follow-up must be preserved for later.
- The user provides multiple distinct bugs, ideas, or TODOs to track.
- Durable tracking truth materially changes: scope, acceptance criteria, priority, blocker, dependency, or resume-critical handoff.

Skip for in-scope implementation moves: experiments, copy/style tweaks, refactors, substeps, or routine progress. When uncertain, default to no capture.

| Situation | Notion action |
| --- | --- |
| New independent or deferred deliverable | Dedupe, then create if absent |
| Material scope, acceptance, priority, blocker, or handoff change | Update the existing task |
| Explicit user request to update a task | Update the requested task |
| Tactic, tweak, substep, or ordinary progress inside active work | None |
| Out-of-scope bug that must not be lost | Dedupe, then create or update matching bug task |

## Target — Notion Command Center

- Tasks database ID: `6950f6d3-79d0-4821-b59f-a2a813d43e78`
- Tasks data source: `f62084c0-3d33-4560-8fce-de2834807ca3`
- Projects data source: `a3e3f8a8-9012-44bd-99aa-51f12a61f4a5`
- Key properties:
  - Title property: `"title"` (REST API `API-post-page` / `API-patch-page`; empty-string `""` in raw SQLite `notion-create-pages`)
  - `Status`: `"To Do"` / `"Doing"` / `"Done"` — **always `"To Do"` (with a space), NEVER `"Todo"`**
  - `Project`: relation to the project page below
  - `Priority`: `High` (data corruption, security, financial, user-blocking) · `Medium` (default) · `Low` (cosmetic / nice-to-have)
  - `Source`: `Idea` (passive capture) · `Rapid-fire` (explicit dump) · `GitHub` · `Manual`
  - `Due`: date if mentioned

### Repo / cwd → Project

| Repo or cwd contains | Project | Project page URL |
| --- | --- | --- |
| `Assembly` | Assembly | `https://app.notion.com/p/406394b0689d8162a0a4c21e11a6d23a` |
| `rental-management` | Rental Command | `https://app.notion.com/p/376394b0689d81d5a191fb89c98a4fe4` |
| `EdiPlatform` | EdiPlatform (RetailReady EDI) | `https://app.notion.com/p/376394b0689d818a9df6c37a31496479` |
| `HealthAggregator` | HealthAggregator | `https://app.notion.com/p/376394b0689d8131b59ec3d6d36cefc2` |
| `mac-command-bar` | MacCommandBar | `https://app.notion.com/p/37a394b0689d810bb21bed03cdafef58` |
| `portfolio-work` | Portfolio Work | `https://app.notion.com/p/376394b0689d81658d54dc24635dda26` |

If cwd and `git remote` do not match a row, infer the project from the topic; ask only if genuinely ambiguous.

## Steps

1. **Identify project** from cwd / `git remote` using the table above.
2. **Dedupe** by searching the Tasks data source for an open (`Status != Done`) task covering the same deliverable. If found, update it only when durable facts changed.
3. **Create the page** with `"Status": "To Do"` (or `"Doing"` if actively being built now), linked `Project`, `Priority`, `Source`, and a plain imperative title. Cite real `file:line` references when in a repo.
4. **Stamp `[TSK-XXXX] - <Title>` immediately (MANDATORY):**
   - Notion assigns `Task ID` (e.g., `TSK-1761`) only after creation.
   - Immediately fetch the new page, read its `Task ID`, and patch `"title"` to **`[TSK-XXXX] - <Title>`** (exact ` - ` separator).
   - Never leave an unprefixed title or placeholder like `[TSK-NEW]` — GitHub-to-Notion sync keys off `[TSK-XXXX]`. Verify the fetched title starts with `[TSK-` before announcing.
5. **Write the full structured body** (via `API-update-page-markdown` or page content):
   - **`## Objective & What Done Looks Like`** — user outcome, problem context, acceptance criteria, and measurable targets.
   - **`## Spec / Plan`** — architecture, affected layers/files (`file:line`), concrete sub-steps, and testing/verification expectations.
   - **`## Out of Scope`** — explicit boundaries and non-goals so later implementers do not drift.
   - **`## Notes`** — edge cases, screenshots/Drive links, open questions (`❓ Q1` / `➡️ Recommended:`), and references.
6. **Screenshots & visual assets:** upload to Google Drive via `~/.local/bin/evidence add <file> --task TSK-XXXX --desc "<what>" && ~/.local/bin/evidence publish TSK-XXXX` and embed/link the Drive URLs in the task body. If a referenced local image is missing or cannot be uploaded, describe what it shows and record its path — never drop it silently.
7. **Announce** with one line: `Captured: [TSK-XXXX] - <Title> → <Project> (<task url>)`. For a batch dump, list each captured task once at the end.
