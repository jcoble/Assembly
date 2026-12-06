#!/usr/bin/env bash
# The verification bench: this lane's window on a private Xvfb display with accessibility on, its Workbox Test host,
# seeded (--ready) or clean unseeded (--fresh) profile, debug or embedded --release binary, and provider summary banner.
#   scripts/bench.sh up [--ready|--fresh] [--release] [--peek]   builds/restores cached binaries and starts the bench
#   scripts/bench.sh down                                        stops everything up started and verifies clean remote cgroup
# Run on the Workbox from a lane worktree (.lane). Exit codes: 0 up (blocked logins listed), 1 failed.
# Each resource is written to $DATA/bench/pids as it starts, so a failure or a signal unwinds only what started.
# Logins are checked but don't stop up: a case whose agent can't sign in is reported BLOCKED by the journey.
#
# A PR verifier works from scripts/verify-pr/prompt.md. On the Workbox, from a lane worktree, nothing of it running:
#   bash scripts/bench.sh up                  --ready (seeded) + debug hybrid shell (Vite HMR on 5180 + LANE_NUMBER); default
#   bash scripts/bench.sh up --fresh          clean empty isolated DB (zero projects/sessions/machines), adapters only
#   bash scripts/bench.sh up --release        builds web/build + release hybrid desktop binary (embedded UI, zero Vite), using binary cache
#   bash scripts/journey.sh chat-steer local  or workbox-test / all; about 50 s a case (scripts/journey.sh says more)
#   bash scripts/bench.sh down                always, also after a failure
# - Assembly always launches in the hybrid shell (Vite HMR in debug, embedded UI in --release).
# - up refuses while the lane's bench is up (down first) and with 6 GB or less available (free -g, "available").
#   It needs Xvfb, openbox, AT-SPI (at-spi2-core), ffmpeg and agent-desktop (~/.local/bin), all on the Workbox.
# - To look at the window while it is up: . "$DATA/bench/env", then agent-desktop snapshot --app assembly-desktop -i
#   lists the controls by accessibility id; scripts/drive/ax.ts presses and types by id.
# - The backend log is appLog in $DATA/bench/state.json. Every bench run on the lane appends to it, without timestamps.
#   $DATA/mac/backend.log is not the bench's (it belongs to desktop.sh serve and app:dev).
# - A journey is a short TypeScript file in scripts/journeys/ on scripts/drive/journey.ts; chat-steer is the only one.
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/lane-env.sh
export PATH=$HOME/.local/bin:$HOME/.cargo/bin:$PATH MSBUILDDISABLENODEREUSE=1 DATA
bench=$DATA/bench
pids=$bench/pids
state=$bench/state.json

say() { printf 'bench: %s\n' "$*"; }
# Fail closed if a profile directory still holds a live or unreadable lock file.
ensure_profile_unlocked() {
  local dir=$1 lock pid rc kill_err
  [ -d "$dir" ] || return 0
  for lock in backend.lock.pid launcher.lock; do
    [ -e "$dir/$lock" ] || continue
    [ -f "$dir/$lock" ] && [ -r "$dir/$lock" ] || { echo "refusing to wipe $dir: unreadable $lock" >&2; return 1; }
    if [ "$lock" = backend.lock.pid ]; then
      pid=$(tr -d '[:space:]' < "$dir/$lock" 2>/dev/null || true)
    else
      pid=$(sed -n 's/.*"launcher"[[:space:]]*:[[:space:]]*\([0-9][0-9]*\).*/\1/p' "$dir/$lock" 2>/dev/null | head -n 1 || true)
    fi
    if ! [[ "$pid" =~ ^[1-9][0-9]*$ ]]; then
      echo "refusing to wipe $dir: malformed $lock" >&2
      return 1
    fi
    set +e
    kill_err=$(kill -0 "$pid" 2>&1)
    rc=$?
    set -e
    if [ "$rc" -eq 0 ] || grep -qi 'permitted' <<< "$kill_err"; then
      echo "refusing to wipe $dir: active $lock held by pid $pid" >&2
      return 1
    fi
  done
}
# Stop one pid we started and check it is gone; say which were already gone. Returns 1 if it won't stop.
stop_pid() {
  local name=$1 pid=$2
  if ! kill -0 "$pid" 2>/dev/null; then say "$name (pid $pid) was already gone"; return 0; fi
  kill "$pid" 2>/dev/null || true
  for _ in {1..50}; do kill -0 "$pid" 2>/dev/null || { say "$name (pid $pid) stopped"; return 0; }; sleep 0.2; done
  kill -KILL "$pid" 2>/dev/null || true
  sleep 0.5
  if kill -0 "$pid" 2>/dev/null; then say "$name (pid $pid) would not stop"; return 1; fi
  say "$name (pid $pid) killed after it ignored TERM"
}

# Gracefully stop a running verify-clip ffmpeg recorder before Xvfb closes so the MP4 finalizes cleanly.
stop_clip_recorder() {
  local clip_state=$bench/clip-state.json clip_pid=''
  [ -f "$clip_state" ] || return 0
  clip_pid=$(grep -oE '"pid"[[:space:]]*:[[:space:]]*[1-9][0-9]*' "$clip_state" 2>/dev/null | head -n 1 | grep -oE '[0-9]+' || true)
  if [[ "$clip_pid" =~ ^[1-9][0-9]*$ ]]; then
    if ! kill -0 "$clip_pid" 2>/dev/null; then
      say "verify-clip ffmpeg (pid $clip_pid) was already gone"
    else
      kill -INT "$clip_pid" 2>/dev/null || true
      for _ in {1..25}; do
        kill -0 "$clip_pid" 2>/dev/null || break
        sleep 0.2
      done
      if kill -0 "$clip_pid" 2>/dev/null; then
        stop_pid 'verify-clip ffmpeg' "$clip_pid" || return 1
      else
        say "verify-clip ffmpeg (pid $clip_pid) stopped"
      fi
    fi
  fi
  rm -f "$clip_state"
}

down() {
  local failed=0 dbus='' atspi='' host='' app='' backend='' vite='' xvfb='' tunnel='' openbox='' peek=''
  [ -f "$pids" ] && . "$pids"
  [ -z "$openbox" ] || stop_pid 'window manager' "$openbox" || failed=1
  [ -z "$peek" ] || stop_pid 'screen-relay peek' "$peek" || failed=1
  stop_clip_recorder || failed=1
  # The window: ui-check.sh's own stop when its state is there, else the pids we copied from it.
  if [ -f "$DATA/ui-check/state" ]; then scripts/ui-check.sh stop || failed=1
  else
    for name in app backend vite xvfb; do [ -z "${!name}" ] || stop_pid "window $name" "${!name}" || failed=1; done
  fi
  [ -z "$tunnel" ] || stop_pid 'tunnel to the host' "$tunnel" || failed=1
  [ -z "$atspi" ] || stop_pid 'AT-SPI bus launcher' "$atspi" || failed=1
  [ -z "$dbus" ] || stop_pid 'D-Bus session' "$dbus" || failed=1
  # Stopping a unit that isn't running is harmless, so the host is always attempted.
  # Surface any pre-stop stray-PID cgroup warnings even when the stop succeeds.
  if said=$(dotnet/scripts/workbox.sh stop 2>&1); then
    warnings=$(awk '/^WARNING:/{show=1} show && (/^WARNING:/ || /^  pid=/){print; next} {show=0}' <<< "$said")
    [ -z "$warnings" ] || printf '%s\n' "$warnings" >&2
    say "Workbox Test host $BOX_UNIT stopped"
  elif grep -q 'not loaded' <<< "$said"; then
    say "Workbox Test host $BOX_UNIT was not installed"
  else
    printf '%s\n' "$said" >&2
    say "Workbox Test host $BOX_UNIT failed clean cgroup stop"
    failed=1
  fi
  if [ "$failed" = 0 ]; then rm -f "$pids" "$state"; say 'bench down'
  else say "some of it would not stop; kept $pids"; return 1; fi
}

up() {
  local bench_mode='' release_mode=0 peek_mode=0 PEEK_PORT=''
  if [ "${ASSEMBLY_UI_CHECK_RELEASE:-0}" = 1 ] || [ "${ASSEMBLY_UI_CHECK_RELEASE:-}" = true ]; then
    release_mode=1
  fi
  while [ "$#" -gt 0 ]; do
    case "$1" in
      --ready)
        [ -z "$bench_mode" ] || { echo 'cannot combine --ready and --fresh' >&2; exit 2; }
        bench_mode=ready
        ;;
      --fresh)
        [ -z "$bench_mode" ] || { echo 'cannot combine --ready and --fresh' >&2; exit 2; }
        bench_mode=fresh
        ;;
      --release)
        release_mode=1
        ;;
      --peek)
        peek_mode=1
        ;;
      *)
        echo "unknown bench up flag: $1" >&2
        exit 2
        ;;
    esac
    shift
  done
  [ -n "$bench_mode" ] || bench_mode=ready

  if [ "$peek_mode" = 1 ] && ! command -v screen-relay >/dev/null 2>&1; then
    echo 'screen-relay is required for --peek; install it manually with:' >&2
    echo '  npm install -g screen-relay && screen-relay install --backend x11 --yes' >&2
    exit 1
  fi

  [ ! -f "$pids" ] || { echo 'bench is up; run scripts/bench.sh down first' >&2; exit 1; }
  [ ! -f "$DATA/ui-check/state" ] || { echo 'ui-check is already running on this lane; run scripts/ui-check.sh stop first' >&2; exit 1; }
  ulimit -n 65536
  [ "$(free -g | awk '/^Mem:/ {print $7}')" -gt 6 ] || { echo '6 GB or less available; not starting' >&2; exit 1; }
  heavy=$(pgrep -c -f 'cargo build|cargo test|rustc|dotnet (build|publish|test)|MSBuild.dll' || true)
  [ "$heavy" -lt 3 ] || { echo "$heavy heavy jobs running; at most three on the machine" >&2; exit 1; }
  mkdir -p "$bench"
  : > "$pids"
  trap 'say "up failed at: $BASH_COMMAND"; down || true; exit 1' ERR
  trap 'say "interrupted"; down || true; exit 130' INT TERM

  local build_args=()
  [ "$release_mode" = 1 ] && build_args+=(--release)
  say "build (${bench_mode}, $([ "$release_mode" = 1 ] && echo release || echo debug))"
  node scripts/drive/build.ts ${build_args[@]+"${build_args[@]}"}

  local profile_root profile_name profile_hash expected_profile fresh_profile profile profile_real
  profile_root=$(realpath -- "$root")
  profile_name=$(basename "$profile_root" | LC_ALL=C sed 's/[^a-zA-Z0-9-]/-/g')
  profile_hash=$(printf '%s' "$profile_root" | sha256sum)
  expected_profile=$HOME/assembly-dev/worktrees/$profile_name-${profile_hash:0:16}
  fresh_profile=${expected_profile}-fresh
  if [ "$bench_mode" = fresh ]; then
    say 'fresh profile (--fresh)'
    profile=$fresh_profile
    profile_real=$(realpath -m -- "$profile")
    [ "$profile_real" = "$profile" ] || { echo 'fresh profile aliases are refused' >&2; exit 1; }
    ensure_profile_unlocked "$profile"
    rm -rf -- "$profile"
    mkdir -p "$profile"
  else
    say 'seed (--ready)'
    profile=$(node scripts/seed-dev.ts --worktree "$root" --if-empty | sed -n 's/^Dev profile: //p')
    [ -n "$profile" ]
  fi
  export ASSEMBLY_UI_CHECK_PROFILE=$profile
  say 'adapters (built locally, the way app:dev does)'
  versions=$(node scripts/package-adapters.ts resolve)
  # One bundle per set of versions, built once: the packager refuses to overwrite a bundle.
  adapters=$DATA/local-adapters/$(printf '%s' "$versions" | sha256sum | cut -c1-16)
  if [ ! -f "$adapters/assembly-adapters-linux-x64.json" ] || [ ! -f "$adapters/assembly-adapters-linux-x64.tar.gz" ]; then
    local adapters_stage="$adapters.tmp.$$"
    rm -rf -- "$adapters_stage" "$adapters"
    mkdir -p "$(dirname "$adapters")"
    if ! node scripts/package-adapters.ts build linux-x64 "$versions" "$adapters_stage" > "$bench/adapters.log" 2>&1; then
      rm -rf -- "$adapters_stage"
      false
    fi
    mv -- "$adapters_stage" "$adapters"
  fi
  export ASSEMBLY_LOCAL_ADAPTERS=$adapters

  say 'accessibility: private D-Bus session and AT-SPI'
  read -r address dbus < <(dbus-daemon --session --fork --print-address=1 --print-pid=1 | paste -sd' ')
  printf 'dbus=%s\n' "$dbus" >> "$pids"
  export DBUS_SESSION_BUS_ADDRESS=$address
  setsid /usr/libexec/at-spi-bus-launcher --launch-immediately > "$bench/atspi.log" 2>&1 &
  printf 'atspi=%s\n' "$!" >> "$pids"
  for _ in {1..50}; do busctl --user status org.a11y.Bus >/dev/null 2>&1 && break; sleep 0.1; done
  busctl --user set-property org.a11y.Bus /org/a11y/bus org.a11y.Status IsEnabled b true
  [ "$(busctl --user get-property org.a11y.Bus /org/a11y/bus org.a11y.Status IsEnabled)" = 'b true' ]

  say "Workbox Test host $BOX_UNIT"
  printf 'host=%s\n' "$BOX_UNIT" >> "$pids"
  dotnet/scripts/workbox.sh serve > "$bench/host.log" 2>&1 || { tail -20 "$bench/host.log" >&2; false; }

  local ui_args=(start "--$bench_mode")
  [ "$release_mode" = 1 ] && ui_args+=(--release)
  say 'window'
  scripts/ui-check.sh "${ui_args[@]}" > "$bench/window.log"
  grep -E '^(xvfb|vite|app|backend)=' "$DATA/ui-check/state" >> "$pids"
  display=$(sed -n 's/^DISPLAY=//p' "$DATA/ui-check/state")
  # agent-desktop lists windows through the window manager (_NET_CLIENT_LIST), so the display gets one: openbox, with
  # the window undecorated and at 0,0, where the tree's bounds and the screen agree.
  say 'window manager'
  cat > "$bench/openbox.xml" <<'XML'
<?xml version="1.0"?>
<openbox_config xmlns="http://openbox.org/3.4/rc">
  <theme><keepBorder>no</keepBorder></theme>
  <applications>
    <application type="normal"><decor>no</decor><position force="yes"><x>0</x><y>0</y></position></application>
  </applications>
</openbox_config>
XML
  DISPLAY=$display setsid openbox --sm-disable --config-file "$bench/openbox.xml" > "$bench/openbox.log" 2>&1 < /dev/null &
  printf 'openbox=%s\n' "$!" >> "$pids"
  for _ in {1..50}; do DISPLAY=$display xwininfo -id "$(head -1 "$DATA/ui-check/window")" | grep -q 'Absolute upper-left Y:  0' && break; sleep 0.1; done
  DISPLAY=$display xwininfo -id "$(head -1 "$DATA/ui-check/window")" | grep -q 'Absolute upper-left Y:  0'

  if [ "$peek_mode" = 1 ]; then
    PEEK_PORT=$((8180 + ${LANE_NUMBER:-0}))
    say "peek (screen-relay on 127.0.0.1:$PEEK_PORT)"
    setsid screen-relay up --bind 127.0.0.1 --port "$PEEK_PORT" --backend x11 --display "$display" --desktop none > "$bench/peek.log" 2>&1 < /dev/null &
    printf 'peek=%s\n' "$!" >> "$pids"
    say "Mac tunnel: ssh -N -L $PEEK_PORT:127.0.0.1:$PEEK_PORT workbox"
    say "Peek URL: http://127.0.0.1:$PEEK_PORT"
  fi

  say 'machine, projects and provider summary'
  BENCH_STATE=$state BENCH_PIDS=$pids BENCH_DISPLAY=$display BENCH_DBUS=$DBUS_SESSION_BUS_ADDRESS BENCH_APP_LOG=$profile/backend.log \
    BENCH_MODE=$bench_mode BENCH_RELEASE=$release_mode BENCH_PROFILE=$profile BOX_UNIT=$BOX_UNIT \
    DESKTOP_PORT=$DESKTOP_PORT TOKEN_FILE=$TOKEN_FILE BOX_PORT=$BOX_PORT BOX_TOKEN_FILE=$BOX_TOKEN_FILE BOX_DATA=$BOX_DATA \
    DATA=$DATA node scripts/drive/bench-setup.ts
  trap - ERR INT TERM
  say "bench up; state $state"
  if [ "$peek_mode" = 1 ]; then
    printf 'export BENCH_STATE=%q DISPLAY=%q DBUS_SESSION_BUS_ADDRESS=%q BENCH_MODE=%q BENCH_RELEASE=%q PEEK_PORT=%q\n' \
      "$state" "$display" "$DBUS_SESSION_BUS_ADDRESS" "$bench_mode" "$release_mode" "$PEEK_PORT" > "$bench/env"
  else
    printf 'export BENCH_STATE=%q DISPLAY=%q DBUS_SESSION_BUS_ADDRESS=%q BENCH_MODE=%q BENCH_RELEASE=%q\n' \
      "$state" "$display" "$DBUS_SESSION_BUS_ADDRESS" "$bench_mode" "$release_mode" > "$bench/env"
  fi
}

case "${1:-}" in
  up) shift; up "$@" ;;
  down) down ;;
  *) echo 'usage: scripts/bench.sh up [--ready|--fresh] [--release] [--peek]|down' >&2; exit 2 ;;
esac
