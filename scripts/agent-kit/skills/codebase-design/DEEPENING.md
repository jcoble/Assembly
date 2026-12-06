# Deepening

How to deepen a cluster of shallow modules safely, given its dependencies. Uses the vocabulary in [`SKILL.md`](SKILL.md): **module**, **interface**, **seam**, **adapter**, **leverage**, **locality**.

## Dependency categories

Classify a deepening candidate's dependencies first; the category decides how the deepened module is tested across its seam.

### 1. In-process

Pure computation, in-memory state, no I/O. Always deepenable: collapse the shallow wrappers and test through the deepened module's interface directly. No adapter needed.

### 2. Local-substitutable

Dependencies with fast local stand-ins (in-memory SQLite, isolated temp directories, scripted local sockets). Deepenable directly; keep the stand-in seam internal rather than leaking a port into the module's external interface.

### 3. Remote but owned (Ports & Adapters)

Services you own across a network or process seam (remote backend relay, WebSocket transport, internal RPC). Define a port at the seam: the deep module owns the state/logic; production uses the network adapter and tests use an in-memory or scripted adapter.

### 4. True external (Adapter boundary)

Third-party providers, OS APIs, or external SaaS you do not control (such as ACP provider CLIs behind Assembly's provider adapter boundary, or third-party HTTP APIs). Keep external quirks strictly inside the adapter; inject the port into the deep module so tests can swap a fake adapter.

## Seam discipline

- **One adapter means a hypothetical seam; two adapters means a real one.** Do not add a port unless at least two adapters are justified (e.g., production + test, or multiple providers). Single-adapter indirection fails the deletion test.
- **Internal seams vs external seams.** Keep internal testing seams private to the module's implementation; do not widen the public interface just for tests.

## Testing strategy: replace, don't layer

- Delete obsolete unit tests for removed shallow wrappers when tests at the deepened module's interface cover the behaviour (**One way only**).
- Write tests only when they meet the **3-Kind test rule** (concurrency/races/hard edge cases, bug regressions, or high-level feature contracts through the interface).
- Assert on observable outcomes through the interface, never internal structure; tests should survive internal refactors unchanged.
