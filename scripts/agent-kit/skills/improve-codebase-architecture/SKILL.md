---
name: improve-codebase-architecture
description: >-
  Scan a codebase for deepening opportunities, publish a self-contained visual HTML
  report to ~/Workbox/ (and Google Drive + Notion Library ADR when tracked), then
  refine the chosen candidate with the user. Zero docs committed to git.
---

# Improve Codebase Architecture

Surface architectural friction and propose **deepening opportunities** that turn shallow pass-through clusters into deep, testable, AI-navigable modules.

Load the `codebase-design` skill first for the shared vocabulary (**module**, **interface**, **depth**, **seam**, **adapter**, **leverage**, **locality**) and principles (the deletion test, "the interface is the test surface", "one adapter = hypothetical seam, two = real"). Preserve established project terms such as FSD layers/slices (`web/`) and provider adapter boundaries (`dotnet/Assembly.Infrastructure/Providers/`).

## Process

### 1. Scope & explore (YAGNI)

Deepening pays off most where code actually changes:

- If the user named a subsystem, layer, or pain point, scan there directly.
- Otherwise inspect recent commit hotspots (`git log --oneline -n 60 --stat`) to focus on areas under active churn.

Check the project's **Notion Library** for existing domain glossary terms and ADRs first (never create `GLOSSARY.md` or `docs/adr/` in git).

Spawn a read-only sub-agent to walk the target area and report concrete friction:
- Concepts split across many tiny shallow modules with interfaces nearly as complex as their implementations.
- Pass-through wrappers that fail the **deletion test**.
- Pure helpers extracted solely for testability while real bugs hide in caller coordination (poor **locality**).
- Provider, transport, or storage details leaking across a **seam**.
- Untestable or brittle seams blocking clean Kind 1/Kind 3 tests.

### 2. Render a self-contained HTML report in `~/Workbox/`

Write a single self-contained HTML file **outside the git repo** to:

`~/Workbox/architecture-review-<repo>-<YYYYMMDD-HHMM>.html`

Follow [`HTML-REPORT.md`](HTML-REPORT.md) (Tailwind + Mermaid via CDN mixed with hand-crafted SVG/CSS before-and-after visuals). Each candidate card includes:
- **Files**: involved paths.
- **Problem**: one crisp sentence on what hurts.
- **Solution**: plain-English deepening change.
- **Benefits**: locality, leverage, and testability gains.
- **Before / After diagram**: visual side-by-side showing shallowness collapsing into depth.
- **Recommendation strength**: `Strong`, `Worth exploring`, or `Speculative` badge + dependency category tag.
- **ADR callout** (only when friction justifies reopening an existing Notion Library ADR).

End with a **Top recommendation** card. Do **not** propose detailed interfaces yet.

When tracking or sharing with Jesse, upload the HTML report to Google Drive via:
```bash
~/.local/bin/evidence add ~/Workbox/architecture-review-<repo>-<timestamp>.html --task TSK-XXXX --desc "Architecture review candidates"
~/.local/bin/evidence publish TSK-XXXX
```
and link the Drive URL on the active Notion task or Notion Library page. Tell the user the local path and Drive link, then ask: `"Which of these would you like to explore?"`

### 3. Decision interview & Notion Library ADR

Once the user picks a candidate, walk the decision tree directly with them (constraints, dependencies, seam placement, FSD/adapter boundaries, what old code gets deleted, and which 3-Kind tests remain) using `❓ Q1` / `➡️ Recommended:` choices where needed:

- **Explore alternative interfaces?** Use `codebase-design` → [`DESIGN-IT-TWICE.md`](../codebase-design/DESIGN-IT-TWICE.md) parallel sub-agents.
- **New or sharpened domain term?** Record it in the project's **Notion Library** glossary (never in git).
- **Candidate rejected for a load-bearing reason?** Offer to record an ADR in the **Notion Library** so future reviews do not re-suggest it (skip ephemeral "not right now" reasons).
- **Candidate approved for implementation?** Capture or update its Notion Command Center task (`capture-task`) with the full spec, deletion plan (**One way only**), and 3-Kind testing decisions.
