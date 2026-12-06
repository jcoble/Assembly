---
name: code-review
description: >-
  Two-axis cold diff review since a fixed point (commit, branch, tag, or merge-base):
  Standards (repo AGENTS.md, Notion Coding Practices, and Fowler smells) vs Spec
  (Notion TSK-XXXX task/spec faithfulness). Spawns both axes as parallel sub-agents
  and reports them side by side. Pairs with assembly-orchestrate Stage 4 on large PRs.
---

# Code Review (Two-Axis Cold Review)

Two-axis review of the diff between `HEAD` and a fixed point:

- **Standards**: does the code conform to this repo's `AGENTS.md`, folder rules, Notion Coding Practices, and the Fowler smell baseline?
- **Spec**: does the code faithfully implement the originating Notion `TSK-XXXX` spec without missing requirements or scope creep?

Both axes run as **parallel sub-agents** so neither pollutes the other's context. In Assembly, use this alongside **Stage 4 (Orchestrator line-by-line diff review)** in `assembly-orchestrate` for large or cross-layer diffs (`> 500` lines).

## Process

### 1. Pin the fixed point

Use the fixed point supplied by the user (default to `main` if reviewing a lane/PR branch and the user says "review this branch").

Confirm `git rev-parse <fixed-point>` succeeds and `git diff <fixed-point>...HEAD` is non-empty before spawning sub-agents. Capture:
- Diff command: `git diff <fixed-point>...HEAD`
- Commit list: `git log <fixed-point>..HEAD --oneline`

### 2. Fetch the Notion spec source

Locate the originating spec in this order (never look for git `docs/`, `specs/`, or `.scratch/`):

1. `Task: TSK-XXXX <url>` in commit messages or `tsk-XXXX` in the branch name → fetch the Notion Command Center task via Notion MCP (plus any linked child Master Spec page).
2. A Notion `TSK-XXXX` ID, Notion URL, or explicit spec source supplied by the user.
3. If no spec exists, skip the Spec sub-agent and report `"no spec available"` under `## Spec`.

### 3. Gather the standards sources

Collect:
- Root `AGENTS.md` and every touched subfolder's `AGENTS.md` (e.g., `desktop/AGENTS.md`, `dotnet/AGENTS.md`, `web/AGENTS.md`, `scripts/AGENTS.md`).
- The project's Notion Coding Practices page (for Assembly: [Assembly Coding Practices](https://app.notion.com/p/41e394b0689d812d8e77da536e185228)).

Plus the **Fowler smell baseline** below (applies across repos):
- **Repo standards win**: a documented repo rule overrides the baseline; suppress any smell the repo endorses.
- **Judgement calls only**: skip anything deterministic linters/guards already enforce (`guard-frontend.ts`, `scripts/lint.sh`, `cargo clippy`, `dotnet format`). Label each smell as a heuristic, not a hard violation.

Match the diff against:
- **Mysterious Name**: identifier doesn't reveal what it holds/does → rename; if no honest name comes, the design is murky.
- **Duplicated Code**: same logic shape repeated across hunks/files → extract shared shape.
- **Feature Envy**: method reaches into another object's data more than its own → move onto the envied data.
- **Data Clumps**: same fields/params travel together → bundle into one type.
- **Primitive Obsession**: raw string/number standing in for a domain concept → small domain type.
- **Repeated Switches**: same `switch`/`if`-cascade on the same discriminant recurs → polymorphism or shared map.
- **Shotgun Surgery**: one logical change forces scattered edits across many files → consolidate into one module.
- **Divergent Change**: one module edited for several unrelated reasons → split by reason to change.
- **Speculative Generality**: abstractions, flags, or fallbacks the spec didn't ask for → delete (KISS/YAGNI, One way only).
- **Message Chains**: deep `a.b().c().d()` caller navigation → hide behind one method.
- **Middle Man**: pass-through wrapper that only delegates → delete and call direct.
- **Refused Bequest**: subclass/implementer ignoring inherited contract → replace with composition.

### 4. Spawn both sub-agents in parallel

Launch both read-only sub-agents (`pro` model recommended) in the same turn:

**Standards sub-agent brief:**
- Diff command, commit list, repo/folder `AGENTS.md` paths, Notion Coding Practices URL/excerpts, and the full Fowler smell baseline above.
- Instructions: "Report per file/hunk: (a) hard violations of documented repo standards (cite file + rule), including leftover old paths violating One-way-only, `<= 600` line breaches, missing cancellation/teardown, `"thread"` UI copy, or non-3-Kind tests; (b) baseline smells spotted (name smell + quote hunk, marked as judgement call). Skip anything automated linters already enforce. Under 400 words."

**Spec sub-agent brief:**
- Diff command, commit list, and the fetched Notion `TSK-XXXX` spec / acceptance criteria.
- Instructions: "Report: (a) spec requirements missing or partial; (b) behavior added that the spec did not ask for (scope creep); (c) implemented requirements that look wrong or break local/remote symmetry. Quote the exact spec line for each finding. Under 400 words."

### 5. Aggregate without merging

Present `## Standards` and `## Spec` side by side, verbatim or lightly cleaned. Do **not** merge or cross-rank findings — keeping the axes separate prevents a Standards pass from masking a Spec failure (or vice versa).

End with a one-line summary: total findings per axis and the worst issue within each axis.
