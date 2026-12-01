#!/usr/bin/env bash
# Temporary TOS safety guard: refuses headless `agy -p` / `agy --print` invocations in tracked code and scripts
# until Jesse lifts the Antigravity sub-agent/headless restriction post-Dec 2.
set -euo pipefail
cd "$(dirname "$0")/../.."
pattern='(^|[^A-Za-z0-9_./-])([A-Za-z0-9_./~-]+/)?agy[[:space:]]+([^;&|\n]*[[:space:]])?(-p|--print|--prompt)([[:space:]=]|$)'
hits=$(git grep -nE "$pattern" -- '*.cs' '*.ts' '*.js' '*.svelte' '*.rs' '*.sh' '*.py' \
  ':!scripts/lint.d/35-no-agy-headless.sh' ':!scripts/hooks/merge-guard.ts' ':!*.test.ts' ':!*.test.sh' ':!dotnet/Assembly.Tests/') || rc=$?
rc=${rc:-0}
[ "$rc" -le 1 ] || { echo "agy headless guard: git grep failed ($rc); refusing" >&2; exit 2; }
[ -z "$hits" ] && { echo "agy headless guard: none"; exit 0; }
while IFS= read -r hit; do
  echo "agy headless guard: $hit invokes headless agy (-p/--print), which is forbidden under the active TOS block" >&2
done <<<"$hits"
exit 1
