# HTML Report Format

Render the architectural review as a single self-contained HTML file at `~/Workbox/architecture-review-<repo>-<YYYYMMDD-HHMM>.html` (never inside the git repo). Use Tailwind and Mermaid via CDN; mix Mermaid for call/dependency graphs with hand-built CSS/inline SVG for editorial before/after depth diagrams.

## Scaffold

```html
<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8" />
    <title>Architecture review — {{repo}}</title>
    <script src="https://cdn.tailwindcss.com"></script>
    <script type="module">
      import mermaid from "https://cdn.jsdelivr.net/npm/mermaid@11/dist/mermaid.esm.min.mjs";
      mermaid.initialize({ startOnLoad: true, theme: "neutral", securityLevel: "loose" });
    </script>
    <style>
      .seam { stroke-dasharray: 4 4; }
      .leak { stroke: #dc2626; }
      .deep { background: linear-gradient(135deg, #0f172a, #1e293b); }
    </style>
  </head>
  <body class="bg-stone-50 text-slate-900 font-sans">
    <main class="max-w-5xl mx-auto px-6 py-12 space-y-12">
      <header>...</header>
      <section id="candidates" class="space-y-10">...</section>
      <section id="top-recommendation">...</section>
    </main>
  </body>
</html>
```

## Header

Repo name, date, and a compact legend: solid box = module, dashed line = seam, red arrow = leakage, thick dark box = deep module. No introductory prose; go straight into candidates.

## Candidate card (`<article>`)

Let diagrams carry the weight. Keep prose sparse and grounded in `codebase-design` vocabulary (plus established repo terms like FSD slices and provider adapters):

- **Title**: short imperative deepening name (e.g., `"Collapse session sync wrappers into one seam"`).
- **Badge row**: `Strong` (emerald), `Worth exploring` (amber), or `Speculative` (slate), plus dependency category (`in-process`, `local-substitutable`, `ports & adapters`, `adapter boundary`).
- **Files**: monospaced list (`font-mono text-sm`).
- **Before / After diagram**: two side-by-side columns (~320px tall) so comparison requires zero scrolling.
- **Problem**: one sentence.
- **Solution**: one sentence (explicitly naming deleted wrappers).
- **Wins**: bullets `<= 6` words each naming depth, locality, leverage, or test surface gains.
- **ADR callout** (only if reopening an existing Notion Library ADR): one line in an amber box linking the Notion ADR.

## Diagram patterns (vary to fit the candidate)

- **Mermaid `flowchart` / `sequenceDiagram`**: dependency tangles or multi-hop round trips; colour leakage red and the deepened module dark.
- **Hand-built boxes & inline SVG arrows**: thick-bordered deep module with faded internals.
- **Cross-section bands** (`border-l-4`): 5–6 thin pass-through layers collapsing into 1 cohesive band.
- **Mass diagram**: interface height vs implementation height (shallow wide interface vs tall deep implementation).
- **Call-graph collapse**: nested call tree collapsed into one box.

## Top recommendation

One larger closing card: candidate name, one sentence on why to tackle it first, and an anchor link to its card.

## Tone

Plain English, zero hedging, zero filler. Name gains precisely: `"locality: retry logic concentrates in one module"`, `"leverage: one interface across N callers"`, `"deletion test: removes 4 pass-through wrappers"`.
