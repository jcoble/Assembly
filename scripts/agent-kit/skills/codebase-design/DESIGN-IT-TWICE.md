# Design It Twice

When exploring alternative interfaces for a non-trivial module or deepening candidate, use this parallel sub-agent pattern (Ousterhout's "Design It Twice": your first interface idea is rarely the cleanest).

Uses [`SKILL.md`](SKILL.md) vocabulary: **module**, **interface**, **seam**, **adapter**, **leverage**, **locality**.

## Process

### 1. Frame the problem space

Before spawning sub-agents, write a concise problem-space frame:

- Constraints the interface must satisfy (perf, cancellation, local/remote parity, FSD or adapter boundaries).
- Dependencies and their categories from [`DEEPENING.md`](DEEPENING.md).
- A short illustrative usage sketch grounding the constraints (not a finished proposal).

Share it with the user if present, then immediately launch Step 2.

### 2. Spawn 3+ parallel sub-agents

Spawn 3–4 independent read-only sub-agents (`pro` model recommended) in parallel. Give each the full technical brief (file paths, coupling, dependency categories, project domain terms from the **Notion Library** glossary) and a distinct design constraint so their proposals are radically different:

- **Agent 1**: Minimize the interface — 1–3 entry points max, maximum leverage per call.
- **Agent 2**: Optimize for the 90% caller — make the default flow trivial and safe by construction.
- **Agent 3**: Design strictly around clean ports & adapters at the cross-process / provider seam.
- **Agent 4** (optional): Push complexity down into data/state transitions so callers stay purely declarative.

Each sub-agent outputs:
1. Interface (entry points, params, invariants, error/cancellation modes).
2. Caller usage example.
3. Complexity hidden behind the seam.
4. Dependency & adapter strategy ([`DEEPENING.md`](DEEPENING.md)).
5. Trade-offs: where leverage and locality are strong vs thin.

### 3. Compare and recommend

Present each design briefly, compare them on **depth**, **locality**, **seam placement**, and **deletion-test simplicity**, then give one clear, opinionated recommendation (or hybrid) — never dump an unranked menu.
