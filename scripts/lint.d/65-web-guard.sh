#!/usr/bin/env bash
# The web frontend guard (web/scripts/guard-frontend.ts): FSD v2.1 boundaries, no timers outside the locked
# TIMER_ALLOWLIST, no requestAnimationFrame outside RAF_ALLOWLIST, no raw Promises outside socketChannel.ts,
# no Chat rows/ traffic, no @tauri-apps imports, <= 600 lines and TypeScript-only.
set -euo pipefail
cd "$(dirname "$0")/../.."
command -v node >/dev/null || { echo "web guard: no node on PATH; refusing" >&2; exit 2; }
node web/scripts/guard-frontend.ts
