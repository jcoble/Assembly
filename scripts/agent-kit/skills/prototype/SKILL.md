---
name: prototype
description: >-
  Build a fast throwaway prototype to answer a design question (state machine/logic
  feel or radically different UI layouts), output self-contained HTML to ~/Workbox/,
  upload to Google Drive, and link the verdict on the Notion task. Never commit
  throwaway prototype branches to git.
---

# Prototype

A prototype is **throwaway code that answers one concrete design question**. The question decides the shape.

## Pick a branch

- **"Does this logic / state model feel right?"** → [`LOGIC.md`](LOGIC.md). Build a single self-contained HTML file in `~/Workbox/<slug>-prototype.html` (free-play actions + tabbed guided walkthroughs) that drives the state machine through awkward edge cases.
- **"What should this UI look like?"** → [`UI.md`](UI.md). Build 3 radically different structural UI variations switchable from a bottom bar — either as a self-contained HTML mockup in `~/Workbox/<slug>-mockup.html` (default, zero repo churn) or temporarily inside an isolated uncommitted worktree route while comparing against live app chrome.

If ambiguous and the user is unavailable, default to the branch matching the work (backend/state → `LOGIC.md`; visual layout → `UI.md`) and state the assumption at the top of the prototype.

## Rules that apply to both

1. **Zero git pollution — NEVER commit throwaway prototype branches.** Keep HTML prototypes in `~/Workbox/` (outside git). If testing a temporary UI variant inside a worktree, discard all throwaway variant/switcher files before committing production code.
2. **Trivial to open.** A self-contained HTML file opens directly in any browser with zero server or build step.
3. **In-memory state only.** Do not wire a prototype to live data, real databases, or real mutations.
4. **Skip production polish.** No unit tests, no speculative abstractions, minimal error handling — optimise for fast learning.
5. **Surface state visibly.** Every action (logic) or variant switch (UI) immediately renders the relevant state and what changed.
6. **Capture the verdict in Drive + Notion.** Upload the HTML prototype (and any `1710×990` screenshots) to Google Drive via:
   ```bash
   ~/.local/bin/evidence add ~/Workbox/<file> --task TSK-XXXX --desc "<question & variants>"
   ~/.local/bin/evidence publish TSK-XXXX
   ```
   Link the Drive URL and record the settled decision directly on the active **Notion task** (`[TSK-XXXX]`). Fold only the validated decision into clean production code.
