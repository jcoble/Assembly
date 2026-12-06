# UI Prototype

Generate **3 radically different UI variations** (cap at 5) switchable from a compact floating switcher bar so Jesse can flip between structural options, pick one (or mix pieces), and discard the rest cleanly.

If the question is state transitions or logic, use [`LOGIC.md`](LOGIC.md) instead.

## Two shapes

### Shape A: Self-contained HTML mockup in `~/Workbox/` (default — zero git churn)

Write `~/Workbox/<task-or-slug>-ui-prototype.html` using the app's exact palette, density, and chrome context (sidebar, header, realistic long names and seeded data — never an empty vacuum), with a floating switcher bar toggling `Variant A`, `Variant B`, `Variant C` (`?variant=A|B|C` + `←`/`→` keyboard arrows when no input is focused). Render `1710×990` screenshots for each variant.

### Shape B: Temporary in-worktree route comparison (when real live chrome is essential)

Only when judging against real running app state in an isolated worktree: gate `VariantA` / `VariantB` / `VariantC` behind `?variant=` on the target route, stub all mutations (read-only), capture `1710×990` screenshots, and **discard all throwaway variant/switcher files before any commit** (never commit a throwaway prototype branch to git).

## Rules for good variants

- **Structurally different**: distinct layout, information hierarchy, and primary affordance — never three colour-tweaked copies of the same card grid.
- **Realistic data**: long titles, many items, error/loading/zero states — empty shells hide clipping and contrast bugs.
- **Assembly terminology**: user-facing UI always says `"session"` / `"sessions"`, never `"thread"`.
- **Read-only stubs**: never wire UI prototypes to live mutations or real user data.

## Capture & clean up

1. Upload the HTML mockup and `1710×990` variant PNGs to Google Drive via `~/.local/bin/evidence add` + `evidence publish`.
2. Embed/link the Drive assets and record the winning choice (and why) directly on the **Notion task**.
3. Rewrite the chosen design cleanly into production code following repo rules (`web/AGENTS.md` / `desktop/AGENTS.md`); delete all throwaway variant files and never commit throwaway prototype branches.
