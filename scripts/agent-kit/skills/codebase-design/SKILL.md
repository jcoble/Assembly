---
name: codebase-design
description: >-
  Shared vocabulary and principles for designing deep modules (depth, seam, adapter,
  deletion test, Design-It-Twice). Use when designing or improving a module's interface,
  choosing where a seam goes, deepening shallow clusters, or comparing alternative designs.
---

# Codebase Design

Design **deep modules**: a lot of behaviour behind a small interface, placed at a clean seam, testable through that interface. The aim is leverage for callers, locality for maintainers, and testability for everyone.

## Glossary

Use these terms consistently when discussing module design (while preserving established project terms like **FSD layers/slices** in `web/` and **provider adapter boundaries** in `dotnet/Assembly.Infrastructure/Providers/`):

- **Module**: anything with an interface and an implementation (a function, class, slice, package, or subsystem).
- **Interface**: everything a caller must know to use the module correctly — type signature, invariants, ordering constraints, error modes, configuration, and performance/cancellation rules.
- **Implementation**: what lives inside a module. Distinct from **Adapter**: a thing can be a small adapter with a large implementation (a SQLite repository) or a large adapter with a small implementation (an in-memory fake). Use "adapter" when the seam is the topic; "implementation" otherwise.
- **Depth**: leverage at the interface — the behaviour a caller or test exercises per unit of interface it must learn. **Deep** = small interface + rich implementation; **shallow** = interface nearly as complex as the implementation.
- **Seam** _(Michael Feathers)_: the location where a module's interface lives and where behaviour can vary or be substituted without editing callers.
- **Adapter**: a concrete implementation that satisfies an interface at a seam (for example, a provider ACP adapter at Assembly's provider adapter boundary, or an in-memory test stand-in).
- **Leverage**: what callers get from depth — more capability per unit of interface learned.
- **Locality**: what maintainers get from depth — change, bugs, knowledge, and verification concentrate in one place. Fix once, fixed everywhere.

## Deep vs shallow

```text
Deep module (aim for this)             Shallow module (avoid)
┌──────────────────────────┐           ┌────────────────────────────────┐
│     Small Interface      │           │        Large Interface         │
├──────────────────────────┤           ├────────────────────────────────┤
│                          │           │      Thin pass-through         │
│   Deep Implementation    │           └────────────────────────────────┘
│                          │
└──────────────────────────┘
```

When shaping an interface, ask:
- Can I reduce the number of entry points?
- Can I simplify parameters and hide invariants inside?
- Can I keep provider or transport differences strictly behind the adapter seam?

## Principles

- **Depth is a property of the interface, not the implementation.** A deep module may compose small internal helpers; they stay private behind its seam.
- **The deletion test.** Imagine deleting the module. If complexity vanishes, it was a pass-through wrapper — delete it (**One way only**). If complexity scatters across N callers, it earns its keep.
- **The interface is the test surface.** Callers and tests cross the same seam. If a test must inspect internals to verify behaviour, the seam is the wrong shape.
- **One adapter means a hypothetical seam; two adapters means a real one.** Do not introduce a port or abstraction unless at least two concrete implementations justify it (YAGNI).
- **Project conventions fit inside this model.** In Assembly, FSD v2.1 slices (`web/src/{features,entities,shared}`) expose a small `index.ts` interface, and provider quirks stay behind the provider adapter boundary (`dotnet/Assembly.Infrastructure/Providers/`). Look up domain terms in the project's **Notion Library** glossary rather than inventing git docs.

## Designing for testability

1. **Accept dependencies, don't hard-wire them** at the seam when substitution is genuinely needed (two+ adapters).
2. **Return results instead of mutating caller state** where pure logic can be isolated.
3. **Keep surface area small** — fewer entry points and simpler inputs mean fewer, higher-signal tests (aligned with the 3-Kind test rule).

## Going deeper

- **Deepening a cluster given its dependencies**: [`DEEPENING.md`](DEEPENING.md) (4 dependency categories, seam discipline, replace-don't-layer testing).
- **Exploring alternative interfaces**: [`DESIGN-IT-TWICE.md`](DESIGN-IT-TWICE.md) (parallel sub-agent design comparison on depth, locality, and seam placement).
