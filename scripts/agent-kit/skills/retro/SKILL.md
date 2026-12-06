---
name: retro
description: Conduct a retrospective on a coding session to improve hooks, linters, rules, skills, and tool economy for future runs.
---

# Session Retrospective

Suggest concrete improvements to the coding agent's **environment** (hooks, linters, rules, skills, Notion practices, tooling) based on primary session evidence.

## Steps

1. Read the `writing-for-agents` skill before proposing any edit to `AGENTS.md` or a `SKILL.md`.
2. Read the primary sources for the target session (transcript logs, git diff/commits, Notion task/runbook). If no session is named, default to the current session.
3. Audit candidates across these categories:

- **Automated checks (mechanical violations — default target):** Did the agent make a mistake a deterministic check could have prevented? Check existing repo guardrails first (`scripts/lint.sh`, `scripts/lint.d/`, `web/scripts/guard-frontend.ts`, `.githooks/`, `.agents/hooks.json`, `scripts/agent-kit/hooks.json`, CI workflows) so an unwired or broken check is fixed rather than reinvented.
  - Any **mechanical** rule (banned API, import boundary, syntax pattern, file size, unsafe command, Notion property typo) goes into **`scripts/lint.d/`**, **`web/scripts/guard-frontend.ts`**, or an **AGY PreToolUse hook** — NOT prose in `AGENTS.md`.
- **Judgement-call standards:** Reserve **Notion Coding Practices** (and project Notion Library docs) for genuine **judgement calls** no deterministic check can replace (architecture, module seams, review heuristics). Never create git `CODING_STANDARDS.md` or `docs/` files.
- **Navigation pointers:** Did the agent burn turns finding files, contracts, or hidden coupling? Add a crisp pointer to the owning folder's `AGENTS.md` or relevant skill — never duplicate what the repo already states.
- **Rule & skill bloat (`AGENTS.md` / `SKILL.md`):** Identify always-loaded rules that should move to a deterministic check, a disclosed skill, or Notion Coding Practices.
- **No-ops:** Hunt sentences in `AGENTS.md` or skills that the model already follows by default; cut whole no-op sentences.
- **Tool economy:** Flag expensive or repetitive CLI/MCP loops that a focused script or better query would eliminate.
- **Information access:** Flag missing read-only visibility (logs, state dumps, schema inspection) that forced guesswork.

4. Present candidates ordered by severity, naming the exact destination (`scripts/lint.d/`, AGY hook, Notion Coding Practices, folder `AGENTS.md`, or skill) for each.

## Routing Reference

| Finding type | Where it goes |
| --- | --- |
| Mechanical rule (pattern, import, size, forbidden command/property) | `scripts/lint.d/`, `web/scripts/guard-frontend.ts`, `.githooks/`, or AGY hook (`hooks.json`) |
| Cross-file judgement call or design heuristic | Project **Notion Coding Practices** / Notion Library |
| Repeatable multi-step workflow | Skill (`scripts/agent-kit/skills/` globally or `.agents/skills/` per repo) |
| High-signal invariant or navigation pointer | Root or subfolder `AGENTS.md` (keep tiny; always loaded every turn) |

Implementation agents operate under the highest context pressure (exploration, edits, debugging); review agents and automated hooks have the lowest pressure. Push enforcement to deterministic hooks first, review/Notion practices second, and `AGENTS.md` last.
