---
name: committee
description: >-
  Multi-agent Committee design, visual mockup, parallel implementation, and
  matrix-verified shipping workflow. Use whenever Jesse gives a big feature,
  complex user flow, UX/visual polish pass, or testing architecture idea that
  deserves deep upfront thinking: 3 independent Pro Architects build an
  exhaustive State & User-Flow Matrix (100+ scenarios from brand-new-user zero
  state to full power-user state), 2 independent Pro Reviewers harden the
  architecture directly in Notion (zero stranded brain/ specs), interactive
  self-contained HTML mockups + 1710x990 renders are reviewed by 2 more Pro
  Mockup Reviewers and embedded directly inside the Notion task, followed by
  parallel multi-track implementation, line-by-line diff review, matrix-driven
  independent Pro real-window verification with chaptered video proofs, GitHub
  Codex resolution, and clean PR handoff.
---

# Committee Workflow Playbook

Use this skill whenever Jesse asks for a **Committee** pass — or gives a major product flow, architecture, UX polish pass, or QA strategy idea that must be thought through exhaustively from first principles before writing production code.

You are the **Committee Chair / Orchestrator**. You never rush into coding on a big idea. You drive **6 structured stages** using parallel independent `pro` subagents so blind spots, dead-end zero-state user flows, UX polish gaps, and cross-layer traps are caught *before* a single line of production code is written.

---

## 0. Non-Negotiable Committee Invariants

1. **Notion is the SOLE Source of Truth (ZERO Stranded `brain/` Specs!):**
   - Always create or update the Command Center task (`database_id: "6950f6d3-79d0-4821-b59f-a2a813d43e78"`, `Project: "406394b0-689d-8162-a0a4-c21e11a6d23a"`, `Status: "To Do"` or `"Doing"` — never `"Todo"`), read back its auto-assigned `Task ID`, and **immediately** patch `"title"` to **`[TSK-XXXX] - <Clear Plain-English Title>`**.
   - **NEVER strand the Master Spec, Matrix, or Plan in `<artifactDir>/TSK-XXXX-*.md`!** Publish the full Master Spec & State Matrix directly into the Notion `[TSK-XXXX]` page via `API-update-page-markdown` (or, for huge matrices `> 25 KB`, create a child Notion page under `[TSK-XXXX]` and link `**Master Spec & Matrix:** [link]` right at the top of `[TSK-XXXX]`). Ephemeral `brain/.../scratch/` files may hold raw subagent synthesis intermediates only while drafting — never as the durable spec!
2. **Embed Mockups, Chaptered Videos & Google Drive Links Directly in Notion:**
   - Every visual mockup PNG (`1710×990`), interactive HTML mockup link, curated verification screenshot, and auto-sliced chaptered video (`<= 120s`) linked in the PR **MUST also be embedded/linked directly inside the Notion `[TSK-XXXX]` task page** (`image` external URLs `https://drive.google.com/uc?export=view&id=<id>` + clickable Chrome/Drive links + clickable chapter timestamp index).
3. **Zero Silent Workarounds & Strict `BLOCKED` vs `Not covered` Discipline:**
   - Every stage starts from a **brand-new user with zero CLIs/projects/machines installed** and scales up to multi-machine power users.
   - Never assume prerequisites exist, never silently pre-install dependencies behind the scenes to manufacture a `PASS`, and **never** downgrade a `BLOCKED` required scenario into `Not covered`!
   - `Not covered` is ONLY for explicitly out-of-scope or owner-deferred items (e.g., `"Phone APK not rebuilt for this PR"` or `"Interactive browser OAuth login deferred to Jesse's walkthrough"`). If any required matrix scenario cannot execute due to missing CLI/auth/host/regression, the verifier **MUST return `VERDICT: BLOCKED` or `FAIL`** (hard-enforced by the `gh pr ready` receipt gate).
4. **Source of Truth, Design Discipline & Terminology:**
   - Durable app/user state lives in **SQLite (`assembly.db`)** (`PreferenceStore` for KV policy or typed tables for relational queries); strictly transient progress ticks live in in-memory reactive topics.
   - Apply **Design-It-Twice & Deletion-Test** thinking during Stages 1–2 (deep modules, smallest clean interface, **One way only** — delete old code as replacements land).
   - Always use Assembly terminology: **`session` / `sessions`**, never `"thread"`.
   - When asking Jesse product choices, use **`❓ Q1` / `➡️ Recommended:`** worded so `"yes"` accepts the recommendation.
5. **Parallelize Everything Independent & Manage Session Length:**
   - Launch Architects, Reviewers, Mockup Reviewers, and Implementation Tracks in parallel in the same turn; wait reactively (never poll); kill finished subagents once their output is absorbed.
   - **Session budget:** A full Committee pass can run large. If Stages 1–3 complete with `>= 3` compactions, checkpoint cleanly to Notion `[TSK-XXXX]` + Live Runbook and spin up a fresh Orchestrator session for Stages 4–6!
6. **Follow All `assembly-orchestrate` & `AGENTS.md` Safety Rules:**
   - Isolated lanes via `scripts/lane.sh new`, never live data (`~/assembly-dotnet` / macOS prod), never saved machines (`workbox` / `agent-workbox`), commit/PR as `jcoble-agents`, never merge without Jesse's approval, `<= 600` line ceiling, `AGENTS.md` 3-Kind test rule, all three providers (Claude Code, Codex, Antigravity) allowed via ACP (no headless `agy -p`).

---

## Stage 0 — Frame the Problem & Author the Seed Notion Task

1. Create/update the Command Center task (`Project = Assembly`, `Status = Doing`), immediately patch its title to **`[TSK-XXXX] - <Clear Plain-English Title>`**, and write Jesse's exact requirements, constraints, surfaces, `What Done Looks Like`, and `Out of Scope` directly into the Notion page.
2. Decide mode:
   - **Full Feature / UX Committee:** Stages 1 → 2 → 3 → [Optional Human Visual Gate] → 4 → 5 → 6.
   - **Architecture / Strategy / QA Plan Committee:** Stages 1 → 2 → [Optional HTML Visual Overview in Stage 3] → publish hardened Master Plan directly in Notion (`[TSK-XXXX]`, `Status = To Do`, `Triage = ready-for-human`) for Jesse to approve & kick off.

---

## Stage 1 — Three Independent `pro` Architects Build the Exhaustive Matrix

Spawn **3 independent `pro` Architect subagents** (`Model: "pro"`, `TypeName: "research"` or read-only `"self"`) **in parallel**, each with a distinct domain lens:
- **Feature/UX Committee example split:**
  - **Architect 1:** Legacy (`mac-command-bar`) + current (`Assembly`) parity audit & backend/state/persistence/remote lifecycle.
  - **Architect 2:** Brand-new-user zero-state journey, every intermediate state, cancel/rollback/drift/repair, offline & multi-machine edge cases.
  - **Architect 3:** UI/UX information architecture, visual hierarchy, contrast/ring semantics, GPUI + SvelteKit hybrid boundaries, idle-CPU & memory invariants.
- **System/QA Committee example split:**
  - **Architect 1:** Infrastructure, sandboxing/isolation, parallel scaling & RAM budget.
  - **Architect 2:** Security, credentials/auth boundaries, secret hygiene & deterministic guardrails.
  - **Architect 3:** Matrix sharding, end-to-end functional proof, and fix/escalation loop.

**Mandatory Architect Deliverable:**
- An exhaustive **State & User-Flow Matrix** (80–150+ concrete scenarios where applicable) enumerating starting state × user action × machine topology (local / remote / offline / mixed) × failure/cancel/drift edge cases, with explicit expected UI, backend state, persistence, and recovery path.
- Zero code edits in Stage 1.

**Chair Synthesis (Direct to Notion!):**
- Reconcile contradictions, apply KISS/YAGNI & **One way only**, and publish the **Draft Master Spec & Matrix directly into Notion** (inline on `[TSK-XXXX]`, or as a linked child Notion page `Master Spec & Matrix` when `> 25 KB`).

---

## Stage 2 — Two Independent `pro` Reviewers Stress-Test the Notion Spec

Kill the Stage 1 Architects and spawn **2 fresh independent `pro` Reviewers** (`Model: "pro"`, read-only) **in parallel** to read the Notion spec directly and attack it against the **real codebase**:
- **Reviewer 1 (Architecture, State, Persistence, Platform Mechanics & Safety):** SQLite vs ephemeral topics, race conditions, RPC/hook timeouts, process-group cancellation, shared resource GC, local/remote `hardContract` symmetry, Workbox + Mac parity, security boundaries.
- **Reviewer 2 (Brand-New-User UX, Completeness & Edge Cases):** Walk the matrix as a first-time user with nothing installed, then as a multi-machine power user. Flag dead ends, silent wait gaps, confusing copy, `"thread"` regressions, z-order/occlusion traps (`PassthroughSurface` vs GPUI), and missing teardown paths.

**Chair Hardening (Direct to Notion!):**
- Fold every valid P0/P1/P2 finding directly into the Notion Master Spec & Matrix and record the **Dual Pro Review Ledger** on `[TSK-XXXX]`.
- Kill the Stage 2 Reviewers.

*(If this is a Plan-Only / Strategy Committee task, stop here with `Status = To Do`, `Triage = ready-for-human` and present `❓ Q1..Qn` decisions + clickable Notion link for Jesse to approve & kick off!)*

---

## Stage 3 — Interactive Self-Contained HTML Mockup + Dual `pro` Mockup Review

For any UI-facing feature or visual polish pass, **ALWAYS** mock it up before coding:
1. Build a **single self-contained interactive HTML mockup** (`~/Workbox/TSK-XXXX-interactive-mockup.html`) using Assembly's exact dark palette, typography, brand SVGs, crisp contrast, status/attention/error ring outlines, progress bars, drawers, and modals — with a top state-switcher bar letting Jesse click through **every key state**.
2. Preserve working layout structure where it already looks good — elevate visual polish and missing controls without gratuitous redesigns.
3. Render headless browser screenshots at **`1710×990`** for every major state (`~/Workbox/screenshots/TSK-XXXX-mockup-*.png`).
4. Launch **2 fresh independent `pro` Mockup Reviewers** in parallel to inspect EVERY rendered `1710×990` PNG visually (`read_file`) AND check interactive JS/CSS (`0` console errors). Flag clipping, low contrast, cramped widths, `"thread"` wording, or missing affordances.
5. Apply mockup fixes, re-render PNGs, upload BOTH the interactive HTML mockup AND curated mockup PNGs via:
   ```bash
   ~/.local/bin/evidence add <file> --task TSK-<id> --desc "<what it proves>" --key
   ~/.local/bin/evidence publish TSK-<id>
   ```
   and **embed every mockup PNG + the clickable HTML mockup Drive link directly inside Notion `[TSK-XXXX]`**.
6. **Human Visual Review Gate (when requested):** Pause with `Triage = ready-for-human` until Jesse signs off!

---

## Stage 4 — Parallel Multi-Track Implementation + Cross-Track Audit

Follow **`assembly-orchestrate` Stages 2–4**:
1. Create an isolated lane via `scripts/lane.sh new tsk-XXXX-<slug>` (`free -g` > 6 GB available).
2. Split implementation across **non-overlapping parallel tracks** (e.g., `.NET` backend, Rust GPUI shell/IPC, SvelteKit Hybrid UI, scripts/tooling) with explicit **Hard File Ownership Boundaries** and one verbatim canonical contract table copied into every Implementer brief.
3. Run a **Cross-Track Contract & Line-by-Line Orchestrator Diff Review** (plus optional cold 2-axis `code-review` on large diffs) checking every field name, `<= 600` line ceiling, `pnpm --dir web build`, `cargo fmt`/`clippy`, `.NET`/script tests, `bash scripts/lint.sh`, and idle CPU/memory invariants. Fix every defect before verification.

---

## Stage 5 — Matrix-Driven Independent `pro` Real-Window Verification

Follow **`assembly-orchestrate` Stage 5**, strengthened with the **Committee Matrix**:
1. Launch a fresh independent read-only **`pro` Verifier** driving real native `assembly-desktop` (`1710×990`) against **Tier 2 (`--fresh`)** and/or **Tier 1 (`--ready`)** isolated profiles and the lane's `workbox-test` service (`9807..9887`).
2. Verify systematically against the **Notion Master Spec Matrix** (reporting a Scenario Coverage Ledger mapping matrix IDs to `PASS (Live)` / `PASS (Unit)` / `BLOCKED` / `NOT COVERED`):
   - Every onboarding, install/adopt/repair/uninstall, update, and error/rollback flow in scope.
   - Live real-provider Local + `workbox-test` matrix whenever chat/agents/providers are touched.
   - Record crisp `1710×990` verification video via `scripts/drive/verify-clip.ts` + auto-slice into a chaptered **`<= 120s`** highlight reel via `scripts/drive/video-slice.ts` (opt-in `--split` clips for huge multi-flow Committee runs; never during CPU/RSS benchmarks!).
   - Orchestrator visually inspects **every** PNG with `read_file`, probes the MP4, and runs `node scripts/drive/verify-receipt.ts ack <sha>`.
3. **Never silently bypass a blocker.** Any blocked required scenario -> `VERDICT: BLOCKED` -> fix or escalate to Jesse. Iterate fix → targeted recheck until **`VERDICT: PASS`** (`blocked: []`).
4. Confirm spotless teardown (`scripts/bench.sh down` -> 0 stray local/remote processes or cgroup children).

---

## Stage 6 — Embedded Proofs, Codex Review Resolution, Full CI & Clean Handoff

1. Upload curated real-window screenshots + chaptered highlight video via `evidence add ... --key` + `evidence publish TSK-XXXX`.
2. Update **BOTH** the PR description (`jcoble-agents`) **AND** Notion `[TSK-XXXX]` with clickable Drive links, embedded visual proofs, interactive HTML mockup link, chaptered video + timestamp index, provider matrix, verified `<host>:<port> (<unit>)`, Merge Danger, and `Not covered`.
3. Mark PR Ready (`gh pr ready <num>` — verified by `agy-pre-tool.ts` receipt gate), watch GitHub Codex (`chatgpt-codex-connector`) and full CI (`ci.yml` + `pr-policy.yml`) via reactive `schedule` timers (`TimerCondition: "any"`).
4. Fix every real Codex finding with Kind 1/2 tests, reply with fix commit SHA, resolve all threads (`0` unresolved), and confirm **100% green CI** (`MERGEABLE`).
5. Update Notion Live Runbook (`<= 6,500` chars), kill idle subagents, and hand Jesse a crisp summary with clickable PR, Notion task, interactive mockup, chaptered video, Drive proof links, and `pnpm try-pr <num>` one-liner for Mac preview. **Never merge without Jesse's approval.**
