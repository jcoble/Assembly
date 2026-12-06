---
name: diagnosing-bugs
description: Diagnosis loop for hard bugs and performance regressions. Use when the user says "diagnose" or "debug this", or reports something broken, throwing, failing, or slow.
---

# Diagnosing Bugs

A discipline for hard bugs and performance regressions. Skip phases only when explicitly justified.

When exploring the codebase, check the repo's `AGENTS.md` and the project's **Notion Library** (domain glossary and ADRs) for the modules you are touching.

## Redact

This skill has you show commands, outputs, and captured artifacts. **Redact every secret first**: write `<REDACTED>` in its place. Build loops against env vars so credentials stay in the environment rather than in what you show. Quote only the lines that carry the signal.

If redacted output is not enough to diagnose the bug, say so and ask the user.

## Phase 1: Build a feedback loop

**This is the skill.** Everything else is mechanical. With a **tight** pass/fail signal for the bug (one that goes **red** on _this_ bug), bisection, hypothesis-testing, and instrumentation all consume it cleanly. Without one, staring at code guesses blindly.

Spend disproportionate effort here. **Be aggressive. Be creative. Refuse to give up.**

### Ways to construct one, in roughly this order

1. **Failing test** at whatever seam reaches the bug (unit, socket, integration).
2. **Curl / WebSocket / HTTP script** against an isolated dev server (never live data).
3. **CLI invocation** with a fixture input, diffing stdout against a known-good snapshot.
4. **Headless browser or native-window drive script** that exercises the UI and asserts on DOM/console/network/state.
5. **Replay a captured trace.** Save a redacted network payload or event log to scratch; replay it through the code path in isolation.
6. **Throwaway harness.** Spin up a minimal subset of the system that exercises the bug path in one command.
7. **Property / stress loop.** For intermittent failures, run 100–1000 iterations or parallel callers to expose the race.
8. **Bisection harness.** If the bug appeared between two commits or versions, automate "check at rev X" for `git bisect run`.
9. **Differential loop.** Run the same input through old vs new (or local vs remote) and diff outputs.
10. **HITL bash script.** Last resort when a human must click: drive them with [`scripts/hitl-loop.template.sh`](scripts/hitl-loop.template.sh) so captured output feeds back cleanly.

### Tighten the loop

Once you have _a_ loop, **tighten** it:

- Faster: cache setup, skip unrelated init, narrow scope.
- Sharper: assert on the exact user symptom, not "didn't crash".
- Deterministic: pin time, seed RNG, isolate temp data, freeze external inputs.

### Non-deterministic bugs

Raise the **reproduction rate** first: loop 100×, parallelise, add contention, narrow timing windows. A 50%-flake bug is debuggable; 1% is not.

### When you genuinely cannot build a loop

Stop and say so explicitly. List what you tried. Ask the user for: (a) access to the reproducing environment, (b) a redacted artifact (log dump, trace, screen recording with timestamps), or (c) permission to add temporary instrumentation. Do **not** hypothesise without a loop.

### Completion criterion: a tight loop that goes red

Phase 1 is done only when you can name **one command** you have **already run at least once** (show the redacted invocation and output) that is:

- [ ] **Red-capable**: exercises the real bug path and fails on the **user's exact symptom**.
- [ ] **Deterministic**: repeats reliably (or high repro rate for races).
- [ ] **Fast**: seconds, not minutes.
- [ ] **Agent-runnable**: runs unattended (human input only via `scripts/hitl-loop.template.sh`).

Jumping to theories before this command exists is the failure mode this skill prevents. No red-capable command, no Phase 2.

## Phase 2: Reproduce + minimise

Run the loop and watch it go **red**:

- [ ] Matches the **user's** failure mode, not an unrelated nearby error.
- [ ] Reproduces across multiple runs.
- [ ] Exact symptom captured (error message, wrong state, timing).

### Minimise

Shrink the repro to the **smallest scenario that still goes red**. Cut inputs, callers, config, data, and steps one at a time, re-running after each cut. Done when removing any remaining element turns the loop green.

## Phase 3: Hypothesise

Generate **3–5 ranked, falsifiable hypotheses** before testing any of them:

> Format: "If `<X>` is the cause, then `<changing Y>` will make the bug disappear / `<changing Z>` will make it worse."

Discard any hypothesis without a concrete prediction. Show the ranked list to the user before testing when they are present; proceed with your ranking if AFK.

## Phase 4: Instrument

Each probe tests one prediction from Phase 3. **Change one variable at a time.**

1. **Debugger / REPL** if supported (one breakpoint beats ten logs).
2. **Targeted logs** at the boundary distinguishing hypotheses, tagged with a unique prefix like `[DEBUG-a4f2]` so cleanup is one grep.
3. **Perf branch**: measure first (baseline timing, profiler, SQLite `EXPLAIN QUERY PLAN`, memory `Pss+SwapPss`), then bisect; never guess on perf regressions.

## Phase 5: Fix + Kind 2 regression test

Follow the **3-Kind test rule** (Kind 2 bug regression: fails before the fix, passes after; never test labels, wording, layout, constants, styling, or mock wiring).

Write the regression test **before the fix**, only when a **correct seam** exists where the test exercises the real bug pattern at the call site.

- **If no correct seam exists, that itself is the finding.** Record it in the Notion task / PR rather than writing a shallow test that gives false confidence.
- **If a correct seam exists:**
  1. Turn the minimised repro into a failing Kind 2 test at that seam.
  2. Watch it go **red** (if reproducing via mutation/fixture, diff against pristine to confirm).
  3. Apply the smallest root-cause fix (no speculative workarounds).
  4. Watch the Kind 2 test go **green**.
  5. Re-run the Phase 1 loop against the original un-minimised scenario.

## Phase 6: Cleanup & record

Required before declaring done:

- [ ] Phase 1 repro loop is green on the original scenario.
- [ ] Kind 2 regression test passes (or missing seam is documented on the Notion task / PR).
- [ ] All `[DEBUG-...]` logs removed (verify via grep).
- [ ] Throwaway harnesses deleted (keep outside git or remove completely).
- [ ] Root-cause hypothesis recorded in the commit message, PR summary, and active Notion `TSK-XXXX` task.
