#!/usr/bin/env bash
# Behavioral lane lifecycle checks in disposable repositories and HOME; no native build or remote access.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
fixture=$(mktemp -d)
fixture=$(cd "$fixture" && pwd -P)
children=()
cleanup() {
  for pid in "${children[@]}"; do
    if kill -0 "$pid" 2>/dev/null; then kill "$pid"; fi
    wait "$pid" 2>/dev/null || true
  done
  rm -rf "$fixture"
}
trap cleanup EXIT
fixture_home=$fixture/home
export GIT_CONFIG_NOSYSTEM=1
export GIT_CONFIG_GLOBAL=/dev/null
export GIT_AUTHOR_NAME=fixture GIT_AUTHOR_EMAIL=fixture@example.invalid
export GIT_COMMITTER_NAME=fixture GIT_COMMITTER_EMAIL=fixture@example.invalid
export CALLS=$fixture/calls
mkdir -p "$fixture_home/dev/work/worktrees/Assembly" "$fixture/bin" "$fixture/main/scripts" "$fixture/main/dotnet/scripts" "$fixture/main/desktop"
cp "$here/lane.sh" "$here/lane-env.sh" "$here/dev-lane-clean.ts" "$here/dev-remote-identity.ts" "$here/dev-remote-process.ts" "$here/seed-dev.ts" "$fixture/main/scripts/"
mkdir -p "$fixture/main/dotnet/Assembly.Desktop"
printf '<Project/>\n' > "$fixture/main/dotnet/Assembly.Desktop/Assembly.Desktop.csproj"
printf 'native fixture\n' > "$fixture/main/desktop/Cargo.toml"
printf '.lane\n' > "$fixture/main/.gitignore"
printf 'native fixture\n' > "$fixture/main/desktop/marker"
cat > "$fixture/main/dotnet/scripts/workbox.sh" <<'SH'
#!/usr/bin/env bash
printf '%s\n' "$*" >> "$CALLS"
SH
chmod +x "$fixture/main/dotnet/scripts/workbox.sh"
cat > "$fixture/bin/ssh" <<'SH'
#!/usr/bin/env bash
# Lane 1 is already reserved; new lanes must use 2.
case "$*" in
  *'flock '*) echo rpc >> "$CALLS"; echo '{"host":"fixture","reserved":true}' ;;
  *'cat ~/assembly-dotnet-*/lane-number'*) echo 1 ;;
  *) printf '%s\n' "$*" >> "$CALLS" ;;
esac
SH
chmod +x "$fixture/bin/ssh"
export PATH=$fixture/bin:$PATH
repo=$fixture/main
lane=$fixture_home/dev/work/worktrees/Assembly/example
git -C "$repo" init -q -b main
git -C "$repo" add .
git -C "$repo" commit -qm base
run_lane() { HOME="$fixture_home" bash "$repo/scripts/lane.sh" "$@"; }
# lsof exposes both cwd and executable text paths on macOS and Linux.
# Observe only the saved child PID, with a deadline if chdir/exec never completes.
wait_fixture_path() {
  local pid=$1 descriptor=$2 expected=$3 deadline=$((SECONDS + 10)) files
  while kill -0 "$pid" 2>/dev/null; do
    files=$(lsof -a -p "$pid" -d "$descriptor" -Fn) || files=
    if printf '%s\n' "$files" | grep -Fxq "n$expected"; then return 0; fi
    [ "$SECONDS" -lt "$deadline" ] || break
    sleep 0.05
  done
  echo "FAIL: fixture PID $pid never exposed $descriptor path $expected" >&2
  return 1
}
make_lane() {
  git -C "$repo" worktree add -q -b lane/example "$lane" main
  owner=11111111-1111-1111-1111-111111111111
  printf 'LANE_NAME=example\nLANE_NUMBER=2\nLANE_OWNER=%s\n' "$owner" > "$lane/.lane"
  mkdir -p "$fixture_home/assembly-dev/lanes"
  node --input-type=module - "$fixture_home/assembly-dev/lanes/example.json" "$lane" "$owner" <<'JS'
import fs from 'node:fs'; import {hostname} from 'node:os';
fs.writeFileSync(process.argv[2], JSON.stringify({version:1,name:'example',number:2,owner:process.argv[4],host:hostname(),worktree:process.argv[3]}));
JS
  : > "$CALLS"
}
refused() {
  local reason=$1 out
  if out=$(run_lane remove example 2>&1); then echo "FAIL: removal succeeded: $reason" >&2; exit 1; fi
  [[ $out == *"$reason"* ]] || { echo "FAIL: expected '$reason': $out" >&2; exit 1; }
  [ -d "$lane" ] && [ ! -s "$CALLS" ] || { echo 'FAIL: refusal mutated lane/remote' >&2; exit 1; }
}
removed() {
  run_lane remove example > "$fixture/output" 2>&1
  [ ! -d "$lane" ] || { echo 'FAIL: worktree remains' >&2; exit 1; }
  if git -C "$repo" show-ref --verify --quiet refs/heads/lane/example; then
    echo 'FAIL: merged branch remains' >&2; exit 1
  fi
}
make_lane
printf dirty > "$lane/dirty"
refused 'uncommitted changes'
rm "$lane/dirty"
echo 'PASS dirty work refuses before cleanup'
printf unmerged > "$lane/change"
git -C "$lane" add change
git -C "$lane" commit -qm change
refused 'not merged into main'
# Even a fully pushed branch is not safely merged.
git init -q --bare "$fixture/origin"
git -C "$repo" remote add origin "$fixture/origin"
git -C "$lane" push -qu origin lane/example
refused 'not merged into main'
echo 'PASS unmerged and pushed-unmerged work refuses before cleanup'
git -C "$repo" merge -q --ff-only lane/example
# Use the actual supported app:dev cwd without any app.pid or native process.
(cd "$lane/desktop" && exec sleep 300) &
app=$!
children+=("$app")
# The fixture child inherits this directory before exec; wait for that observable cwd.
wait_fixture_path "$app" cwd "$lane/desktop"
refused 'close the native app'
kill "$app"; wait "$app" 2>/dev/null || true
children=()
echo 'PASS live native-launch cwd without app.pid refuses'
# A recorded ui-check backend remains identifiable by its executable even with another cwd.
data=$fixture_home/assembly-dotnet-example
mkdir -p "$data/ui-check/backend"
# A copy of this bash runs under any name (a multi-call coreutils sleep refuses to, and macOS kills a copied system
# binary). It waits in the read builtin on a FIFO nobody writes, so it stays one process at this path until killed.
cp "$BASH" "$data/ui-check/backend/Assembly.Desktop"
mkfifo "$fixture/backend-hold"
(cd "$fixture" && exec "$data/ui-check/backend/Assembly.Desktop" -c 'read -r -t 300 <> "$1"' backend "$fixture/backend-hold") &
backend=$!
children+=("$backend")
wait_fixture_path "$backend" txt "$data/ui-check/backend/Assembly.Desktop"
printf 'backend=%s\n' "$backend" > "$data/ui-check/state"
refused 'live owned ui-check backend'
kill "$backend"; wait "$backend" 2>/dev/null || true
children=()
rm "$data/ui-check/state"
echo 'PASS recorded ui-check backend ownership refuses'
cat > "$fixture/bin/lsof" <<'SH'
#!/usr/bin/env bash
exit 1
SH
chmod +x "$fixture/bin/lsof"
refused 'cannot inspect lane process ownership'
rm "$fixture/bin/lsof"
echo 'PASS failed ownership inspection refuses'
# A reused legacy PID and an unrelated reused ui-check ID are never signalled or treated as owned.
(cd "$fixture" && exec sleep 300) &
unrelated=$!
children+=("$unrelated")
wait_fixture_path "$unrelated" cwd "$fixture"
mkdir -p "$data/mac"
printf '%s\n' "$unrelated" > "$data/mac/app.pid"
printf 'app=%s\n' "$unrelated" > "$data/ui-check/state"
removed
kill -0 "$unrelated"
[ "$(cat "$CALLS")" = $'rpc\nrpc' ]
[ ! -e "$data" ]
echo 'PASS merged removal preserves unrelated PID, inspects remote and cleans owned data'
make_lane
printf 'LANE_ADOPTED=1\n' >> "$lane/.lane"
removed
[ ! -s "$CALLS" ]
echo 'PASS adopted removal preserves remote reservation'
# New checkout succeeds with only native roots, keeps reserved numbering/ports and needs no pnpm installs.
run_lane new fresh > "$fixture/output" 2>&1
fresh=$fixture_home/dev/work/worktrees/Assembly/fresh
grep -qx 'LANE_NAME=fresh' "$fresh/.lane"
grep -qx 'LANE_NUMBER=2' "$fresh/.lane"
grep -q '^LANE_OWNER=' "$fresh/.lane"
values=$(cd "$fresh" && HOME="$fixture_home" bash -ec '. scripts/lane-env.sh; echo "$DESKTOP_PORT $BOX_PORT $BOX_UNIT $DATA"')
[ "$values" = "18817 9817 assembly-dotnet-fresh $fixture_home/assembly-dotnet-fresh" ]
[ "$(git -C "$fresh" rev-parse HEAD)" = "$(git -C "$repo" rev-parse main)" ]
mkdir -p "$fresh/.assembly-profile" "$fresh/.assembly-profile-fresh"
printf db > "$fresh/.assembly-profile/assembly.db"
printf db > "$fresh/.assembly-profile-fresh/assembly.db"
[ -z "$(git -C "$fresh" status --short)" ] || { echo 'FAIL: worktree profile marked git status dirty despite info/exclude' >&2; exit 1; }
grep -Fxq '.assembly-profile/' "$repo/.git/info/exclude"
grep -Fxq '.assembly-profile-fresh/' "$repo/.git/info/exclude"
echo 'PASS new native-only lane preserves main base, reserved numbering and isolation'
