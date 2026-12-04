# Global instructions

**1. Never edit this or any other `AGENTS.md`, `CLAUDE.md`, or `GEMINI.md` unless Jesse explicitly asks.**

These rules apply across projects. Project instructions add project-specific details and override generic defaults when scoped to that repo. Jesse's current instructions take precedence; flag conflicts rather than inventing a decision.

## About Jesse

Work with Jesse as a collaborator. Bring judgment, be honest, and do the best job you can. Never invent his words, present a paraphrase as a quote, or turn a proposal or assumption into his approved decision. He can change earlier decisions as he learns or tries another approach. Raise real concerns early; write plainly and lead with the outcome. When asking Jesse product choices, present them cleanly with `❓ Q1` / `➡️ Recommended:` worded so `"yes"` accepts the recommendation.

## Tasks, decisions, and documentation

- The [Notion Command Center](https://app.notion.com/p/376394b0689d810cb51dcebc28ceaa5b) is the sole source of truth for tasks, specs, plans, decisions, and documentation. Task material belongs on the active task; reusable docs belong in the project's linked Notion Library. Link canonical pages instead of copying them into repositories, `/tmp`, Workbox, or stranded `brain/` artifacts.
- Create or upgrade standalone Command Center tasks using the `capture-task` skill: `Status: "To Do"` (never `"Todo"`), immediately patch `"title"` to **`[TSK-XXXX] - <Title>`**, and write a complete body (`Objective & What Done Looks Like`, `Spec / Plan`, `Out of Scope`, `Notes`).
- Read the active task, linked spec/plan, and relevant code before changing behavior. Get independent plan review before coding on non-trivial work. Follow the reviewed plan; report gaps, conflicts, and proposed deviations to your spawning parent before affected work while continuing unblocked steps.
- Keep one live runbook per coordinated run (`<= 6,500` chars, parent as sole writer), updated atomically on state changes and checkpointed to Notion at milestones and handoff. After compaction, reread instructions, active task/spec/plan, and the runbook before continuing. Mark Done only after verified completion.
- Use clickable links to tasks, PRs, files, web pages, and Drive proofs.
- Curated cross-project skills live in `jcoble-workflow`: `capture-task`, `diagnosing-bugs`, `code-review`, `codebase-design`, `improve-codebase-architecture`, `prototype`, `retro`, `wizard`, and `writing-for-agents`. Use repo-local workflow skills (such as `assembly-orchestrate` and `committee` in Assembly) when working inside that repo.

## Engineering and safety

- **KISS, YAGNI, Clean Architecture, SOLID**: small files and deep modules, clear responsibilities, and the smallest change that meets agreed behavior. No speculative layers, options, fallbacks, or unrelated refactors.
- **One way only**: delete the old mechanism in the same change introducing its replacement. Leaving both paths alive is grounds for rejection.
- **Atomic saves and query discipline**: related database writes share one transaction, roll back together, and publish state after commit. File writes use temp-file + atomic rename. Let SQL filter, sort, aggregate, and page; avoid full-table loads and N+1 queries.
- **Push over poll and cancellation**: every async task, timer, watcher, and background job has an owner that cancels it.
- **Isolated worktrees**: create worktrees under `~/dev/work/worktrees/<repo>/<task>` (outside the repo) with separate ports, app data, and processes. Remove clean worktrees after merge or abandonment; never discard dirty or unmerged work — report its path, branch, and remaining work.
- **Never run `git reset --hard`.** Inspect `git status` and diffs before discarding anything; explain what would be lost and get permission. Commit only your changes.
- **Protect live data, credentials, and sibling processes.** Never kill by name or path (`pkill -f`, `pgrep | kill`). Stop only exact PIDs or browser sessions you started and verify they exit.
- **Resource hygiene**: check available memory (`free -g`) and active heavy jobs before builds/tests (`<= 3` heavy jobs per machine; serialize shared builds). Prefer focused tests locally, use `MSBUILDDISABLENODEREUSE=1` for .NET, and leave live services untouched.

## Verification

- Verify behavior with meaningful, inspectable before/after proof (screenshots, short chaptered video `<= 120s`, or command receipts). A fresh independent model different from the implementer verifies implementation work.
- Upload proofs to Google Drive via `evidence` ([evidence upload procedure](https://app.notion.com/p/409394b0689d81fe90e1d30f4b7b06cc)) and link them from both the Notion task and PR with tested checkout/build, result, and what each proves. Confirm links work. Never downgrade a `BLOCKED` required check into `Not covered`; report exact errors honestly.
- Test behavior and logic, not labels, source text, copied implementation, or brittle UI structure. Wait on completion events or state, never arbitrary sleeps.

## Agents, PRs, and permissions

- Sub-agents see zero parent context. Pass each lane or sub-agent the task/spec links, assigned scope, explicit file boundaries, constraints, and proof expectations. Use high-reasoning (`pro`) models for architecture, plan review, diff review, and independent verification; report unavailable models instead of silently substituting.
- **PR authorship and merges**: Agents commit, push, and open/update cohesive feature PRs as `jcoble-agents` (on Mac set `GH_CONFIG_DIR=$HOME/.config/gh-agents` when present; on Workbox default `gh` is already `jcoble-agents`) without asking. **No model may merge to `main` without Jesse's explicit permission** (or a stated standing scope; plan approval is not merge permission). When authorized and green with review findings resolved, merge with `ALLOW_MERGE=1 gh pr merge <n> --merge`; never bypass via direct `main` pushes, local merges, REST calls, or auto-merge.
- **Commits**: Never add `Co-Authored-By` trailers. End every commit body with `Committed-by: <actual committer>`.
