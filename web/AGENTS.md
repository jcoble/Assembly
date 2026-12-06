# web/: SvelteKit 5 FSD v2.1 hybrid shell

These rules add to the root `AGENTS.md`. Reference: [Guide: Hybrid Frontend (FSD v2.1)](https://app.notion.com/p/422394b0689d81568a5dfb6eec6378ab).

## Architecture (FSD v2.1)

- Strict downward layer order: `routes > app > pages > features > entities > shared`.
- `routes/` imports only `@/app`. Zero `$lib` imports (use `@/shared`, `@/entities`, `@/features`, `@/pages`, `@/app`).
- Zero cross-slice imports within the same layer (`pages/*`, `features/*`, `entities/*`); import slices via their public `index.ts`.
- UI copy and identifiers facing the user always say **`session` / `sessions`**, never `"thread"`.

## Locked guard (`web/scripts/guard-frontend.ts`)

`web/scripts/guard-frontend.ts` is locked in `scripts/locked-paths.txt` — never edit it or extend its allowlists without Jesse's explicit OK. It enforces:

- Every source file `.ts`/`.svelte`/`.css` is `<= 600` lines; TypeScript-only (zero `.js`/`.mjs`/`.cjs` in `web/src/`).
- Zero `@tauri-apps/*` imports and zero raw `new WebSocket(...)` outside `shared/api/socket/`.
- Zero `setInterval` anywhere; zero `setTimeout` outside `TIMER_ALLOWLIST`; zero `requestAnimationFrame` outside `RAF_ALLOWLIST`. Periodic ticks come from the backend `clock` topic (`backendClockStore`).
- Zero raw Promises (`new Promise`, `.then`, `.catch`, `.finally`) outside `shared/api/socket/socketChannel.ts` — use `async`/`await`.
- Zero Chat `rows` socket calls or subscriptions (GPUIKit owns Chat).

## Svelte 5.56.3 & hybrid shell rules

- **Svelte 5.56.3 optional-param trap:** inside `.svelte` `<script lang="ts">`, optional TS parameters (`function foo(bar?: string)`) **pass `svelte-check`** yet crash WebKit at runtime with `SyntaxError: Unexpected token '?'`. Always write explicit defaults (`bar: string | undefined = undefined`) and verify with `pnpm --dir web build`.
- **GPUI occlusion:** add `data-occludes-chat` to every modal, popover, drawer, menu, or backdrop that overlays the native GPUI chat slot so `nativeChatSlotBridge` punches the hit-test hole cleanly.
- **ScrollArea truncation:** put `min-w-0 w-full` on flex/grid containers inside `<ScrollArea>` so long titles truncate instead of clipping horizontally.
- **Verification gate:** always run `pnpm --dir web check && pnpm --dir web build` after changes (runs `svelte-kit sync`, `svelte-check`, `guard-frontend.ts`, unit tests, and the static build).
