---
name: assembly-orchestrate
description: >-
  Unified end-to-end orchestration playbook for implementing, reviewing,
  verifying, and shipping Assembly changes (features, bug fixes, refactors,
  polish, or parallel multi-lane waves) on Workbox or Mac from a Notion task
  (TSK-XXXX) or a plain-English request. Covers Notion-native task authoring,
  independent Plan Review, isolated worktree lanes and parallel ownership
  boundaries, Implementer delegation, mandatory line-by-line Orchestrator diff
  review, strict zero-workaround real-window Pro verification with receipt
  gating and auto-sliced chaptered video proofs, local Mac PR preview loop
  (scripts/try-pr.ts + bench.sh --peek), jcoble-agents PR authorship, GitHub
  Codex review resolution, full CI, and clean handoff for Jesse to merge.
---

# Assembly Orchestrator Playbook

Use this skill whenever Jesse asks you to implement, fix, polish, verify, or ship work in `Assembly` — whether from a Notion task (`TSK-XXXX`), a parallel wave, or a plain-English request — on **Workbox (Linux)** or **Mac (macOS)**.

You are the **Orchestrator**. Keep your own context sharp and strategic: keep specs and plans in Notion, enforce non-overlapping parallel file ownership, delegate focused coding to Implementer subagents, review **every changed line yourself**, require fresh independent `pro` Verifiers in the real native `assembly-desktop` hybrid window with visually inspected proofs and chaptered video, resolve GitHub Codex reviews and CI, and hand Jesse merge-ready PRs he can test locally on his Mac in seconds.

---

## 0. Non-Negotiable Safety, Notion & Session Invariants

- **Notion is the sole source of truth:** Command Center (`Project = Assembly`, DB `6950f6d3-79d0-4821-b59f-a2a813d43e78`, data source `f62084c0-3d33-4560-8fce-de2834807ca3`, Project page `406394b0-689d-8162-a0a4-c21e11a6d23a`) holds all tasks, specs, plans, decisions, and the Live Runbook (`423394b0-689d-8162-a713-edfbe445d450`, `<= 6,500` chars). Nothing is documented in git, and **never strand specs/plans/matrices in `brain/` artifacts** (enforced by `agy-pre-tool.ts`).
- **Core references:** [Assembly Coding Practices](https://app.notion.com/p/41e394b0689d812d8e77da536e185228), [Guide: Hybrid Frontend (FSD v2.1)](https://app.notion.com/p/422394b0689d81568a5dfb6eec6378ab), and [Reference: .NET WebSocket Contract](https://app.notion.com/p/427394b0689d8155a6e8d25bf28f04da).
- **Session length & compaction discipline:** Scope one orchestrator session to **one initiative or one parallel wave**. Hand off cleanly via Notion Live Runbook and start a fresh orchestrator session after `<= 4` compactions (do not let a single orchestrator drag on across 10+ compactions). After any compaction, `PreInvocation` automatically re-injects the invariant card; re-read the active Notion task and Live Runbook before continuing.
- **Never touch live data:** Never open read-write, start a server against, or delete Jesse's live `~/assembly-dotnet`, `~/.local/share/assembly`, or macOS production app data. Use isolated profiles under `~/assembly-dev/worktrees/<worktree>-<hash>` (never weaken `ui-check.sh`'s allowlist).
- **Remote target:** Connect test apps **only** to `workbox-test`, never to Jesse's saved machines (`workbox` / `agent-workbox`). Serialize live `workbox-test` test runs across parallel lanes (it shares one OS user's provider auth directories).
- **Agents author PRs; Jesse merges:** Commit, push, and open/update PRs as `jcoble-agents` (`source scripts/lane-env.sh` sets `GH_CONFIG_DIR=$HOME/.config/gh-agents` on Mac where `jcoble` is default; on Workbox default `gh` is already `jcoble-agents`) so Jesse (`jcoble`) can review, test locally, approve, and merge. **Never merge to `main` without Jesse's explicit permission.**
- **Never kill by name & never `git reset --hard`:** Never run `pkill -f`, `pgrep | kill`, or `git reset --hard`. Stop only exact PIDs you spawned (or `scripts/bench.sh down` / `scripts/ui-check.sh stop`).
- **Locked paths (never edit without Jesse's explicit OK + `.pinned-approvals`):** Anything listed in `scripts/locked-paths.txt` plus `.agents/hooks.json` (`AGENTS.md`, folder `AGENTS.md`s, `web/scripts/guard-frontend.ts`, `scripts/lint.sh`, core hook scripts, `scripts/check-commit-msg.sh`, `dotnet/Assembly.Tests/Pinned/**`).
- **Providers & ACP policy:** Default to signed-in provider CLIs/adapters; optional user-added OpenAI-compatible API key providers are supported while Anthropic/Google stay subscription sign-in only. All three built-in providers (Claude Code, Codex, Antigravity) work freely through ACP and sub-agents (`agy acp`, native `invoke_subagent`, MCP helpers). **Never** invoke headless `agy -p` / `--print` / `--prompt` (owner preference — ACP and native sub-agents are cleaner). Keep all provider quirks strictly behind adapter boundaries (`dotnet/Assembly.Infrastructure/Providers/`, `ProviderTranscriptAdapters.cs`, `ProviderQuotaService.cs`, `AccountContext.cs`, `agents.json`) — zero provider-name branching in `web/src/`, `desktop/src/`, or `Assembly.Engine/`.
- **Phone client IS ported:** `mobile/` (Flutter Android) and `dotnet/Assembly.Infrastructure/Phone/` (`/phone/v1`) are live in this repo. Never write `"Phone client (not yet ported)"`; only list `Phone client (APK not rebuilt/tested for this change)` under `Not covered` when applicable.
- **Assembly terminology:** User-facing UI always says **`session` / `sessions`**, never `"thread"`.

### 0.1 Environment Parity: Workbox (Linux) vs. Mac (macOS)

| Concern | Workbox (Linux — default for lanes & waves) | Mac (macOS — native polish, Mac-only checks & Jesse's local PR preview) |
| :--- | :--- | :--- |
| **Repo root** | `/home/blackcolours/dev/work/Assembly` | `/Users/blackcolours/dev/work/Assembly` |
| **Worktrees** | `/home/blackcolours/dev/work/worktrees/Assembly/<slug>` | `/Volumes/Files/assembly-worktrees/<slug>` (fallback `/Users/blackcolours/dev/work/worktrees/Assembly/<slug>`) |
| **Build & RAM hygiene** | Check `free -g` before heavy builds/launches (wait if `available <= 6 GB`); `<= 3` concurrent heavy builds; never set `CARGO_TARGET_DIR` in `/tmp`; `export PATH="$HOME/.cargo/bin:$PATH"` in non-login shells. | Stop any running `pnpm hybrid:dev` / `pnpm try-pr` before running `cargo clippy` / `cargo test` in the same worktree. |
| **Real-window launch** | Native `assembly-desktop` via `scripts/bench.sh up [--ready\|--fresh] [--release] [--peek]` on private Xvfb `1710×990`. | Native macOS GPUI window via `pnpm try-pr <pr-num>` (warm `_preview` worktree) or `pnpm hybrid:dev`. |
| **Video capture** | `scripts/drive/verify-clip.ts` (`x11grab` `1710×990` `15fps` `crf 20`) + `scripts/drive/video-slice.ts`. | `scripts/drive/record.ts` macOS `avfoundation` (Retina `2x` crop + `h264_videotoolbox`, requires Screen Recording permission). |
| **Unique verification focus** | Multi-lane automated verification, `workbox-test` lane services (`9807..9887`), Linux `XShape` passthrough, memory `Pss+SwapPss`. | macOS traffic lights, `data-window-drag-region` hitboxes, `WKWebView` transparency (`HoleGeometry`), `⌘` shortcuts, Retina sharpness, live connection to `workbox-test:9897` (`assembly-host.service`). |
| **Cross-machine skills sync** | Assembly skills live in `Assembly/.agents/skills/` (synced via `git pull`); run `node scripts/sync-agent-kit.ts` to keep global `jcoble-workflow` plugin + `~/.codex/AGENTS.md` + `~/.claude/CLAUDE.md` in sync. | Same `git pull` + `node scripts/sync-agent-kit.ts` keeps Mac 100% identical to Workbox. |

---

## 1. Stage 1 — Author & Review the Task in Notion

### Starting from a plain-English request (or upgrading a thin task)
Follow the `capture-task` skill:
1. Dedupe Notion Tasks first (`Project = Assembly`, `Status != Done`).
2. Create the Notion task (`database_id: "6950f6d3-79d0-4821-b59f-a2a813d43e78"`, `Project: "406394b0-689d-8162-a0a4-c21e11a6d23a"`, `Status: "To Do"` — **never** `"Todo"`, title property key `"title"`).
3. **Immediately** read back its auto-assigned `Task ID` (`TSK-XXXX`) and patch `"title"` to **`[TSK-XXXX] - <Imperative Plain-English Title>`**.
4. Write the **full spec & plan directly into the Notion task** via `API-update-page-markdown` (for massive Committee specs `> 25 KB`, create a child Notion page and link `**Master Spec:** [link]` right at the top of the task). Include these mandatory sections:
   - **Objective & What Done Looks Like:** User outcome, measurable perf/memory targets, explicit **Out of Scope / Hard Boundaries**.
   - **Spec, Architecture & Code Boundaries:** Layers changing (`desktop/`, `dotnet/`, `web/`, `mobile/`, `scripts/`), contracts/RPCs, persistence, local + remote (`workbox-test`) symmetry, and old code deleted (**One way only**).
   - **Performance & Memory Invariants:** Idle CPU `< 1%`, zero repeating spinners/timers at rest, bounded caches/payload caps (`< 4 MiB` socket frame), teardown of leases/watchers/adapters.
   - **Testing Decisions (`AGENTS.md` 3-Kind Rule):** Name exact tests and tag each as:
     - **Kind 1:** Concurrency, races, cancellation, restarts, dropped connections, large data, bounds, adversarial/hard edge cases.
     - **Kind 2:** Bug regression (fails before fix, passes after).
     - **Kind 3:** Highest-level end-to-end usable feature check (socket or real window).
     - *(Never test labels, prose, layout, constants, styling, or mock wiring.)*
   - **Real-Window Verification Plan:** Exact user flows to prove, **Seed Tier** (`--ready` vs `--fresh`, Section 5.2), required **Provider × Machine Matrix** (Section 5.1), and required screenshots + chaptered video.
5. **Asking Jesse decisions:** Always do read-only recon first, then present open product choices using `❓ Q1` + `➡️ Recommended:` (worded so `"yes"` accepts the recommendation).

### Independent Plan Review Gate (Mandatory for Non-Trivial Work)
Before writing code on any multi-file, cross-layer, persistence, hooks, or architecture task, spawn **1–2 fresh independent `pro` Plan Reviewers** (`Model: "pro"`, `TypeName: "self"`, read-only) to audit the Notion task directly against the real codebase. Fold every valid P0/P1 finding back into the Notion task (and record the review ledger) **before** spawning Implementers, then kill the reviewer subagent(s).

---

## 2. Stage 2 — Spin Up Isolated Worktree Lane(s) & Parallel Waves

1. **Check the Live Runbook first** (`423394b0-689d-8162-a713-edfbe445d450`) and `scripts/lane.sh list` for active lanes and owned folders. For parallel waves (2–4 lanes or multi-track single-PR):
   - Assign explicit non-overlapping **Hard File Ownership Boundaries** per track/lane and copy one canonical contract table verbatim into every Implementer prompt.
   - Respect `free -g` (`available > 6 GB`) and `<= 3` concurrent heavy Rust/`.NET` builds; serialize live `workbox-test` runs.
2. **Sync `main`:**
   ```bash
   git -C <repo-root> fetch origin main --quiet
   git -C <repo-root> checkout main --quiet
   git -C <repo-root> pull --ff-only origin main
   ```
3. **Create an isolated lane via `scripts/lane.sh new <slug>`:**
   - Configures `.githooks`, isolated ports/data, and a reserved `workbox-test` unit `assembly-dotnet-<slug>.service` (`9807..9887`).
   - Confirm hooks (`git -C <worktree> config core.hooksPath .githooks`).
4. **Content-addressed warm Rust binary cache:** When a lane doesn't change `desktop/`, reuse cached `main` binaries via `cp --reflink=auto` (never raw hardlinks), keyed by `scripts/dev-build-cache.ts` full build input identity (including Cargo profile + embedded `web/build` hash for `--release`).

---

## 3. Stage 3 — Delegate to Feature Implementer Subagent(s)

Spawn ONE fresh Implementer per lane/track (`TypeName: "self"`, `Model: "inherit"`, `Role: "Feature Implementer (<slug>)"`). Because subagents see **zero** parent context, include **every requirement verbatim**:
- Exact worktree path, branch name, Notion `TSK-XXXX` URL, hardened plan/contract table, and explicit **Hard File Boundaries**.
- Read folder `AGENTS.md` files (`AGENTS.md`, `desktop/AGENTS.md`, `dotnet/AGENTS.md`, `web/AGENTS.md`, `scripts/AGENTS.md`) plus Notion FSD v2.1 / `.NET` Contract guides.
- Ceilings & hygiene: every source file `<= 600` lines; zero locked-path edits without `.pinned-approvals`; zero bare `Task.Run`/`.detach()`; zero forbidden timers/raw Promises; TypeScript-only tooling scripts; `AGENTS.md` 3-Kind test rule; Assembly UI says `"session"`, never `"thread"`.
- Required local gates before committing:
  - Focused `.NET` tests (`MSBUILDDISABLENODEREUSE=1 dotnet test dotnet/Assembly.Tests --filter ...`)
  - Focused Rust tests & clippy (`cargo test --manifest-path desktop/Cargo.toml --locked ...` + `cargo clippy --locked --all-targets -- -D warnings` + `cargo fmt --check`) if `desktop/` changed
  - `pnpm --dir web check && pnpm --dir web build` if `web/` changed
  - `node --test scripts/...` if `scripts/` changed
  - `bash scripts/lint.sh` (must pass cleanly)
- Commit footers (`Task: TSK-XXXX <url>`, `Architecture: unchanged`, `TEST-CHANGE:` only when intentionally changing a kept test assertion, final line `Committed-by: <Exact Model>`). Never add `Co-Authored-By`.
- Push branch and open a **Draft PR** as `jcoble-agents`:
  ```bash
  source scripts/lane-env.sh && gh -R jcoble/Assembly pr create --draft --body-file <file>
  ```
  PR body must contain: Task link (`TSK-XXXX`), Summary (with **Merge Danger: One-way / Two-way door + Blast Radius**), User Flow paragraph, Affected Providers, Tests Added (each with 3-Kind reason), Verification plan/results, and `Not covered` (never claim `"Phone client (not yet ported)"`).

Wait reactively — **do not poll** in a loop.

---

## 4. Stage 4 — Mandatory Orchestrator Line-by-Line Diff Review (BEFORE Verification!)

Never send an unreviewed diff to the Verifier or GitHub Codex. Read **every single changed and added line** (`git diff main..HEAD`) yourself! For large/high-risk PRs (`> 500` lines or cross-layer), optionally also invoke Matt Pocock's adapted **`code-review`** skill (cold 2-axis parallel review: Standards + Fowler smells vs Notion Spec faithfulness).

### High-Yield Bug & Memory/Perf Checklist
1. **Svelte 5 & Frontend (`web/`):**
   - Never `function foo(bar?: string)` inside `.svelte` `<script lang="ts">` (Svelte 5.56.3 WebKit runtime `SyntaxError`; always use `bar: string | undefined = undefined` + verify `pnpm --dir web build`).
   - Avoid `$effect` teardown `old_values` resurrection and `ResizeObserver`/`MutationObserver` `$effect` feedback loops.
   - Gate remote RPCs on `machine.connected && Boolean(machine.engine)`; normalize `assembly-remote://` URIs at RPC boundaries.
   - `<ScrollArea>` inside flex rows needs `min-w-0 w-full` and `[data-scroll-area-content] { width: 100%; min-width: 0; max-width: 100%; }`.
   - Overlays above native GPUI slots carry `data-occludes-chat`; top-bar controls clear `data-window-drag-region`; UI copy says `session`, never `thread`.
2. **`.NET` Backend, SQLite & Remote (`dotnet/`):**
   - Whole-session `NOT EXISTS` dedup subqueries; newest-first `DESC LIMIT` live delta queries; cumulative `<= 2 MiB` batch budgets under the `4 MiB` WebSocket cap.
   - Register new RPC records in `[JsonSerializable]` AND remote routing switches (`FileRemoteRoutes`, `MachineForward`, `ServeRun.cs`, `DesktopBackend.cs`); bump `desktop/Cargo.toml` (+ `Cargo.lock`) version when touching `hardContract`.
   - Atomic transactions; publish state after commit; CAS retry on `WorkspaceStore`.
3. **Rust / GPUI / Hybrid Shell (`desktop/`):**
   - Z-order: `PassthroughSurface` (`WKWebView` / WebKitGTK) sits above `GPUIView` — never open GPUI dialogs/popups that overflow native slots.
   - Parity between macOS `HoleGeometry` and Linux `XShapeCombineRectangles`; clean cross-OS `#[cfg(target_os = ...)]`; safe UTF-8 slicing (`is_char_boundary`); `cargo fmt`.
4. **Performance & Memory Gate (Every Diff):**
   - Zero unbounded arrays/maps/textures/blob URLs or deep `$state(new Map())` on large sets; zero leaked timers, `ResizeObserver`s, `files/observe` leases, LSPs, `WebKitWebProcess`es, or idle provider adapters; idle CPU `< 1%`; batch remote RPCs over SSH.

Bounce **all** defects back to the Implementer, inspect every fix commit (`git show <sha>`), and confirm clean before Stage 5.

---

## 5. Stage 5 — Independent Real-Window `pro` Verification (Strict — Zero Workarounds)

Launch a **fresh independent read-only `pro` Verifier** (`Model: "pro"`, `TypeName: "self"`, never edits code or commits!) driving the **real native `assembly-desktop` hybrid window (`1710×990`)** against the lane's `.NET` backend and `web/` bundle (`scripts/bench.sh up` on Workbox; `pnpm try-pr` / `hybrid:dev` on Mac).

### 5.0 Hard Real-User Environment Rules (NEVER Improvise!)
1. **No ad-hoc loose `.dll` workarounds.** Never hand-launch `dotnet Assembly.Remote.dll` on an invented port (`:19797`) — blocked by `agy-pre-tool.ts`.
   - `9797` (`assembly-dotnet.service`) is `origin/main` ONLY.
   - Per-lane remote checks use `scripts/bench.sh up` / `dotnet/scripts/workbox.sh serve` (`assembly-dotnet-<lane>.service` on `9807..9887`).
   - Production packaging/update checks use `scripts/package-checkout.ts` -> `assembly-host.service` on `9897`.
   - Always report the exact target as **`<host>:<port> (<unit>)`**.
2. **NEVER convert `BLOCKED` into `PASS` or `Not covered`!** If a required provider CLI is missing/signed out, a required remote topology cannot run (e.g., EU→EU cannot prove US proxy), a lane port is occupied, or an updater exits `75`, **STOP and return `VERDICT: BLOCKED` with exact errors & PIDs** (`ps -o pid,ppid,etime,stat,args`). A `BLOCKED` or `FAIL` receipt **hard-blocks `gh pr ready`**.
3. **Never hand-edit `agents.json`.** Always go through `dotnet/scripts/agents-file.sh`.
4. **Leave remote cgroups & local processes spotless.** Close sessions/terminals and run `scripts/bench.sh down` (which stops `verify-clip` recorders, `screen-relay` peek, Xvfb, Vite, app, backend, and checks `0` stray remote cgroup child PIDs).

### 5.1 Live Real-Provider Coverage Matrix
- Whenever a change touches **Chat, Sessions, Agents, Sub-Agents, Helpers, Streaming, Tool Calls, Permissions, Suspend/Resume, Usage/Quotas, Auth/Sign-In, Transcripts, or ANY provider path:**
  - Seeded/fake rows alone **NEVER** count as full verification.
  - Inspect actual `agents.json` and installed CLI versions (`claude`, `codex`, `agy`) on **both local and `workbox-test`** first.
  - **Provider-agnostic chat changes:** Run at least one full live turn + tool call on the preferred daily driver (e.g., Antigravity `agy` or Claude Code) locally + `workbox-test`, plus a smoke turn on each other affected provider.
  - **Provider-sensitive / ACP V1–V2 / sub-agent changes:** Run real turns across **every affected provider** (`Claude Code`, `Codex`, `Antigravity` via ACP) on **both local and `workbox-test`**.
  - Report every cell explicitly with CLI version and status (`PASS` / `FAIL` / `BLOCKED` / `NOT AFFECTED`) — never claim blanket coverage. Keep prompts tiny & deterministic (e.g. `"Reply with exact token VERIFY-OK-1 and run pwd"`).

### 5.2 Two-Tier Isolated Seed Profile Judgment
Explicitly pick the profile tier in every Verifier brief:
- **Tier 1 — Pre-Seeded Ready Workspace (`scripts/bench.sh up --ready`):** Steady-state workbench changes (Files, Editor/LSP, Git/PRs, Browser, Agents, Terminal, Usage/Resources) where realistic seeded sessions/projects test scale cleanly.
- **Tier 2 — Fresh Unseeded Profile (`scripts/bench.sh up --fresh`):** **MANDATORY** whenever verifying onboarding, first-run setup, provider install/adopt/sign-in, adding projects, connecting remotes, or starting from zero. *(Run BOTH Tier 2 + Tier 1 when a feature spans onboarding and steady-state scale!)*

### 5.3 High-Res Auto-Sliced Video Proofs, Visual Inspection & Verification Receipt Gate
1. **High-res sliced video (mandatory for UI / interactive / motion PRs):**
   - For scripted journeys: `scripts/journey.sh` records `raw.mp4` (`1710×990`, `15fps`, `crf 20`, `+faststart`) + `steps.jsonl` and slices to `video.mp4 <= 120s`.
   - For interactive Verifier drives:
     ```bash
     node scripts/drive/verify-clip.ts start "$DATA/verify-clip"
     node scripts/drive/verify-clip.ts mark "1. Open feature"
     # ... drive with agent-desktop / scripts/drive/ax.ts / assembly-native-ui ...
     node scripts/drive/verify-clip.ts stop --slice --out ~/Workbox/screenshots/TSK-<id>-verify-highlights.mp4
     ```
   - `video-slice.ts` cuts dead air automatically (Mode A action chapters with `8x` wait bridges + `FFMETADATA1` chapters + clickable Markdown chapter table; Mode B tunable `freezedetect` fallback preserving readable `0.6s/0.4s` bookends).
   - **NEVER record video while measuring idle CPU (`< 1%`) or latency/RSS** (Lavapipe + `libx264` skews CPU metrics; measure perf in a separate unrecorded `--release` step).
2. **Upload curated proofs to Google Drive:**
   ```bash
   ~/.local/bin/evidence add <file> --task TSK-<id> --desc "<what it proves>" --key
   ~/.local/bin/evidence publish TSK-<id>   # NOTE: no --project flag on publish!
   ```
3. **Orchestrator visual inspection & Receipt Gate (Hard-Enforced by `agy-pre-tool.ts`):**
   - Verifier writes canonical receipt **`~/assembly-dev/verify-receipts/<headSha>.json`** via `node scripts/drive/verify-receipt.ts write ...` (fields: `sha`, `kind: "ui"|"non-ui"|"docs"`, `verdict: "PASS"|"FAIL"|"BLOCKED"`, `blocked[]`, `failed[]`, `providers[]`, `screenshots[]`, `video`).
   - Orchestrator **MUST call `read_file` on EVERY screenshot PNG** (checking layout, contrast, clipping, correct Hybrid shell, `"session"` vs `"thread"` copy, Mac drag-regions) and verify `ffprobe` on the highlight MP4, then run:
     ```bash
     node scripts/drive/verify-receipt.ts ack <headSha>
     ```
   - **`gh pr ready` is hard-blocked** unless `~/assembly-dev/verify-receipts/<prHeadSha>.json` proves `verdict === "PASS"`, `blocked: []`, `failed: []`, `inspectedByOrchestrator: true`, bench is stopped, and `video <= 120s` for UI PRs!
   - If `FAIL`: kill finished Verifier, bounce root cause + screenshots to Implementer, review fix diff, and launch a fresh `pro` Verifier to recheck what changed + adjacent regressions until `VERDICT: PASS`.

---

## 6. Stage 6 — Ready PR → GitHub Codex → Full CI → Local Mac Preview & Handoff

1. Kill finished Verifier(s); keep Implementer warm until Codex + CI are 100% green.
2. Update **BOTH** the PR description (`jcoble-agents`) **AND** the Notion `[TSK-XXXX]` task page with:
   - Task link, Summary + **Merge Danger**, User Flow paragraph, Affected Providers + explicit coverage matrix, Tests Added (3-Kind reasons), exact verified `<host>:<port> (<unit>)`, embedded/linked Drive PNGs + chaptered highlight video + clickable timestamp index, and `Not covered`.
3. Mark PR Ready as `jcoble-agents`:
   ```bash
   source scripts/lane-env.sh && gh -R jcoble/Assembly pr ready <num>
   ```
4. Use **reactive `schedule` timers** (`180–240s`, `TimerCondition: "any"`, never polling loops!) to watch:
   - GitHub Codex review (`chatgpt-codex-connector` GraphQL `reviewThreads`).
   - Full CI (`ci.yml` + `pr-policy.yml` + `notion-tasks.yml`).
5. **Handle Codex findings & CI failures:** Verify every finding against real code -> fix with Kind 1/2 tests -> inspect fix diff -> push -> reply to every thread with fix SHA -> resolve all threads (`0` unresolved) -> targeted `pro` recheck + updated receipt if UI/behavior changed. Inspect failed CI via `gh run view <id> --log-failed` (fix ours; rerun unrelated flakes once).
6. **Tight Local Mac Preview Loop (Zero Merge-First Wait & Zero Human Conflict Resolution!):**
   - For **standalone / non-overlapping PRs**, Jesse previews locally on Mac with:
     ```bash
     pnpm try-pr <pr-num>                 # single PR in warm isolated _preview worktree
     pnpm try-pr <pr1> <pr2>              # non-overlapping PRs merged locally together
     pnpm try-pr pull                     # pull newly pushed fixes & rebuild only changed layers
     pnpm try-pr note <pr-num> "<note>"   # send feedback straight back to the PR/agent
     ```
   - **Interdependent / overlapping PR waves (MANDATORY Orchestrator ownership):** Whenever 2+ Ready PRs touch overlapping core files or must be tested together end-to-end (e.g., onboarding + providers + projects), **never ask Jesse to resolve merge conflicts locally**. The Orchestrator resolves conflicts on a disposable combined preview branch (e.g., `origin/jesse-test`), verifies `.NET` / `web` / `desktop` / `lint.sh` green, pushes it, and hands Jesse ONE command:
     ```bash
     pnpm try-pr --branch jesse-test           # isolated _preview worktree & DB, zero conflicts
     pnpm try-pr --branch jesse-test --fresh   # true zero-state onboarding test
     pnpm try-pr pull                          # pull updates whenever the combined branch advances
     ```
   - For zero-build instant peeking into Workbox Xvfb: run `scripts/bench.sh up --peek` and hand Jesse the SSH tunnel + `http://127.0.0.1:<PEEK_PORT>` `screen-relay` URL.
7. **Final Handoff to Jesse:**
   - Kill idle Implementer, update Notion `[TSK-XXXX]` + Live Runbook (`<= 6,500` chars), and give Jesse a concise handoff with clickable PR link, Notion task link, head SHA, `pnpm try-pr <num>` one-liner, review/verification catches, CI green (`MERGEABLE`), and Drive screenshot/video links. **Wait for Jesse to approve/merge.**

---

## 7. Stage 7 — Post-Merge Cleanup & Session Split

Once Jesse merges the PR:
1. Run `scripts/lane.sh remove <slug>` (stops & removes `workbox-test` unit, frees lane slot `1..9`, deletes worktree & local lane data). Confirm `0` stray processes/cgroups.
2. Confirm Notion `[TSK-XXXX]` is `Done` and update Live Runbook (`<= 6,500` chars).
3. If this session has completed a major wave or hit `>= 4` compactions, recommend starting a fresh Orchestrator conversation cleanly from the Live Runbook.

---

## 8. Final Gate Checklist ("What Done Looks Like")

- [ ] Notion `[TSK-XXXX] - <Title>` spec/plan lives directly in Notion (zero stranded `brain/` specs) and passed independent `pro` Plan Review.
- [ ] Every changed source file `<= 600` lines; zero unapproved locked-path edits; `bash scripts/lint.sh`, `pnpm --dir web build`, focused `.NET`/Rust/script tests pass; idle CPU `< 1%`; zero `"thread"` UI regressions.
- [ ] Orchestrator completed full line-by-line diff review before verification.
- [ ] Fresh independent `pro` Verifier returned `VERDICT: PASS` (`blocked: []`) in real native `assembly-desktop` with Orchestrator-inspected screenshots, chaptered video (`<= 120s` for UI PRs), and `verify-receipt.ts ack <sha>` passed.
- [ ] PR authored via `jcoble-agents`, GitHub Codex review resolved (`0` unresolved threads), `ci.yml` + `pr-policy.yml` 100% green (`MERGEABLE`), proofs embedded in BOTH PR and Notion task.
- [ ] All subagents, temporary processes, recorders, `screen-relay`, and remote cgroups stopped cleanly; Live Runbook updated; handed off to Jesse with `pnpm try-pr <num>`.
