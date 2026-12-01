#!/usr/bin/env bash
# Native GPUI hybrid window on a private Xvfb display (ASSEMBLY_HYBRID_SHELL defaults to 1; set 0/false to opt out).
# Run from this lane's checkout.
# scripts/bench.sh up does all of the below and more (accessibility, a window manager, the machine and both projects,
# logins) and is the usual way to start it; journeys (scripts/journey.sh) then drive it by accessibility id.
# By hand: ulimit -n 65536, then build first, only when sources change (one build at a time, after free -g):
# . scripts/lane-env.sh; export CARGO_TARGET_DIR=$DATA/target
# nice -n 10 cargo build --locked --manifest-path desktop/Cargo.toml
# export NUGET_HTTP_CACHE_PATH=$DATA/ui-check/nuget-http-cache MSBUILDDISABLENODEREUSE=1
# nice -n 10 dotnet publish -c Release -o "$DATA/ui-check/backend" dotnet/Assembly.Desktop
# Deploy this lane's Workbox Test host separately, with those exports still set:
# dotnet/scripts/workbox.sh serve lane/ui-check
# Remote: Settings > Connections where the branch has it; before that, start with ASSEMBLY_REMOTE=workbox-test.
# Connect only to Workbox Test.
# Optional seeded data: npm run seed:dev, then ASSEMBLY_UI_CHECK_PROFILE set to the profile it printed for this worktree.
# With the printed DISPLAY exported, type: xdotool type --clearmodifiers 'text'
# Scroll: xdotool click 5 (down), xdotool click 4 (up).
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/lane-env.sh
home=$DATA/ui-check
state=$home/state
export NUGET_HTTP_CACHE_PATH=$home/nuget-http-cache MSBUILDDISABLENODEREUSE=1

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

stop() {
  # The app owns its backend; closing its stdin also stops it after a force quit.
  for name in app backend vite xvfb; do
    pid=${!name:-}
    [ -n "$pid" ] || continue
    if [ "$name" = vite ]; then
      # Vite runs under setsid pnpm ..., so signal its whole process group to stop child node/vite processes too.
      if kill -0 -- "-$pid" 2>/dev/null || kill -0 "$pid" 2>/dev/null; then
        kill -- "-$pid" 2>/dev/null || kill "$pid" 2>/dev/null || true
        for _ in {1..100}; do
          kill -0 -- "-$pid" 2>/dev/null || kill -0 "$pid" 2>/dev/null || break
          sleep 0.2
        done
        if kill -0 -- "-$pid" 2>/dev/null || kill -0 "$pid" 2>/dev/null; then
          echo "pid $pid is still present; state kept at $state" >&2
          return 1
        fi
      fi
      echo "pid $pid is gone"
      continue
    fi
    if kill -0 "$pid" 2>/dev/null; then
      kill "$pid"
      for _ in {1..100}; do
        kill -0 "$pid" 2>/dev/null || break
        sleep 0.2
      done
      if kill -0 "$pid" 2>/dev/null; then
        echo "pid $pid is still present; state kept at $state" >&2
        return 1
      fi
    fi
    echo "pid $pid is gone"
  done
  rm -f "$state"
}
case "${1:-}" in
  start)
    shift
    mode=""
    release_mode=0
    if [ "${ASSEMBLY_UI_CHECK_RELEASE:-0}" = 1 ] || [ "${ASSEMBLY_UI_CHECK_RELEASE:-}" = true ]; then
      release_mode=1
    fi
    while [ "$#" -gt 0 ]; do
      case "$1" in
        --ready)
          [ -z "$mode" ] || { echo 'cannot combine --ready and --fresh' >&2; exit 2; }
          mode=ready
          ;;
        --fresh)
          [ -z "$mode" ] || { echo 'cannot combine --ready and --fresh' >&2; exit 2; }
          mode=fresh
          ;;
        --release)
          release_mode=1
          ;;
        *)
          echo "unknown ui-check start flag: $1" >&2
          exit 2
          ;;
      esac
      shift
    done
    trap 'echo "ui-check: start failed at: $BASH_COMMAND (logs: $home/xvfb.log, $home/vite.log, $home/app.log)" >&2' ERR
    profile_root=$(realpath -- "$root")
    profile_name=$(basename "$profile_root" | LC_ALL=C sed 's/[^a-zA-Z0-9-]/-/g')
    profile_hash=$(printf '%s' "$profile_root" | sha256sum)
    expected_profile=$HOME/assembly-dev/worktrees/$profile_name-${profile_hash:0:16}
    expected_fresh_profile=${expected_profile}-fresh
    profile=$home/mac
    if [ -n "${ASSEMBLY_UI_CHECK_PROFILE:-}" ]; then
      if [ "$ASSEMBLY_UI_CHECK_PROFILE" != "$expected_profile" ] && [ "$ASSEMBLY_UI_CHECK_PROFILE" != "$expected_fresh_profile" ]; then
        echo "profile must be $expected_profile or $expected_fresh_profile" >&2
        exit 1
      fi
      if [ "$mode" = fresh ] && [ "$ASSEMBLY_UI_CHECK_PROFILE" != "$expected_fresh_profile" ]; then
        echo "--fresh requires profile $expected_fresh_profile" >&2
        exit 1
      fi
      if [ "$mode" = ready ] && [ "$ASSEMBLY_UI_CHECK_PROFILE" != "$expected_profile" ]; then
        echo "--ready requires profile $expected_profile" >&2
        exit 1
      fi
      profile=$(realpath -m -- "$ASSEMBLY_UI_CHECK_PROFILE")
      [ "$profile" = "$ASSEMBLY_UI_CHECK_PROFILE" ] || { echo 'profile aliases are refused' >&2; exit 1; }
    elif [ "$mode" = fresh ]; then
      profile=$(realpath -m -- "$expected_fresh_profile")
      [ "$profile" = "$expected_fresh_profile" ] || { echo 'profile aliases are refused' >&2; exit 1; }
    elif [ "$mode" = ready ]; then
      profile=$(realpath -m -- "$expected_profile")
      [ "$profile" = "$expected_profile" ] || { echo 'profile aliases are refused' >&2; exit 1; }
    fi
    [ ! -f "$state" ] || { echo 'stop this lane first' >&2; exit 1; }
    [ "$(free -g | awk '/^Mem:/ {print $7}')" -gt 6 ] || { echo '6 GB or less available; not starting' >&2; exit 1; }
    build_profile=debug
    [ "$release_mode" = 1 ] && build_profile=release
    desktop_bin=$DATA/target/$build_profile/assembly-desktop
    [ -x "$desktop_bin" ] || { echo "missing desktop binary: $desktop_bin" >&2; exit 1; }
    [ -x "$home/backend/Assembly.Desktop" ] || { echo "missing backend binary: $home/backend/Assembly.Desktop" >&2; exit 1; }
    if [ "$mode" = fresh ]; then
      ensure_profile_unlocked "$profile"
      rm -rf -- "$profile"
    fi
    mkdir -p "$home/runtime" "$home/cache" "$home/data" "$profile"
    chmod 700 "$home/runtime"
    # The backend home needs the providers; the adapters install once into this lane's DATA.
    # ASSEMBLY_LOCAL_ADAPTERS, when set (scripts/bench.sh), is a locally built bundle to install instead of the release.
    if [ -n "${ASSEMBLY_LOCAL_ADAPTERS:-}" ]; then
      dotnet/scripts/agents-file.sh "$DATA/adapters" "$profile/agents.json" "$ASSEMBLY_LOCAL_ADAPTERS"
    elif ! dotnet/scripts/agents-file.sh "$DATA/adapters" "$profile/agents.json"; then
      echo "ui-check: no compatible published adapter release; building local bundle" >&2
      versions=$(node scripts/package-adapters.ts resolve)
      local_adapters=$DATA/local-adapters/$(printf '%s' "$versions" | sha256sum | cut -c1-16)
      if [ ! -f "$local_adapters/assembly-adapters-linux-x64.json" ] || [ ! -f "$local_adapters/assembly-adapters-linux-x64.tar.gz" ]; then
        adapters_stage="$local_adapters.tmp.$$"
        rm -rf -- "$adapters_stage" "$local_adapters"
        mkdir -p "$(dirname "$local_adapters")"
        if ! node scripts/package-adapters.ts build linux-x64 "$versions" "$adapters_stage" > "$home/adapters.log" 2>&1; then
          rm -rf -- "$adapters_stage"
          exit 1
        fi
        mv -- "$adapters_stage" "$local_adapters"
      fi
      dotnet/scripts/agents-file.sh "$DATA/adapters" "$profile/agents.json" "$local_adapters"
    fi
    # The backend token goes in TOKEN_FILE, where scripts/bench.sh and the other scripts read it.
    lane_config=$(mktemp "$home/backend/lane.json.XXXXXX")
    cat > "$lane_config" <<JSON
{"port":$DESKTOP_PORT,"home":"$profile","tokenFile":"$TOKEN_FILE","remotePort":$BOX_PORT,"remoteTokenFile":"$BOX_TOKEN_FILE"}
JSON
    mv -- "$lane_config" "$home/backend/lane.json"
    export XDG_RUNTIME_DIR=$home/runtime XDG_CACHE_HOME=$home/cache XDG_DATA_HOME=$home/data
    export VK_ICD_FILENAMES=/usr/share/vulkan/icd.d/lvp_icd.json
    export ASSEMBLY_BACKEND_DIR=$home/backend
    export ASSEMBLY_THEMES_DIR=$root/desktop/themes
    unset WAYLAND_DISPLAY
    app= backend= vite= xvfb=
    trap 'stop' EXIT
    : > "$home/display"
    setsid Xvfb -displayfd 3 -screen 0 1710x990x24 -nolisten tcp 3> "$home/display" > "$home/xvfb.log" 2>&1 &
    xvfb=$!
    printf 'xvfb=%s\n' "$xvfb" > "$state"
    for _ in {1..50}; do
      [ -s "$home/display" ] && break
      kill -0 "$xvfb"
      sleep 0.1
    done
    [ -s "$home/display" ]
    export DISPLAY=:$(cat "$home/display")
    printf 'DISPLAY=%s\n' "$DISPLAY" >> "$state"
    hybrid_shell=${ASSEMBLY_HYBRID_SHELL:-1}
    case "$hybrid_shell" in
      0|false|FALSE|False|no|NO|No)
        unset ASSEMBLY_WEBVIEW_URL ASSEMBLY_HYBRID_URL
        ;;
      *)
        export ASSEMBLY_HYBRID_SHELL=1
        if [ "$release_mode" = 1 ]; then
          unset ASSEMBLY_WEBVIEW_URL ASSEMBLY_HYBRID_URL
        else
          hybrid_port=${ASSEMBLY_HYBRID_PORT:-$((5180 + ${LANE_NUMBER:-0}))}
          if [ ! -d "$root/web/node_modules" ]; then
            pnpm --dir "$root/web" install --frozen-lockfile --prefer-offline > "$home/vite-install.log" 2>&1
          fi
          setsid pnpm --dir "$root/web" dev --host 127.0.0.1 --port "$hybrid_port" --strictPort > "$home/vite.log" 2>&1 < /dev/null &
          vite=$!
          printf 'vite=%s\n' "$vite" >> "$state"
          for _ in {1..150}; do
            curl -fsS "http://127.0.0.1:$hybrid_port/" >/dev/null 2>&1 && break
            kill -0 "$vite"
            sleep 0.2
          done
          kill -0 "$vite"
          curl -fsS "http://127.0.0.1:$hybrid_port/" >/dev/null 2>&1
          unset ASSEMBLY_HYBRID_URL
          export ASSEMBLY_WEBVIEW_URL="http://127.0.0.1:$hybrid_port/"
        fi
        ;;
    esac
    setsid nohup nice -n 10 "$desktop_bin" > "$home/app.log" 2>&1 &
    app=$!
    printf 'app=%s\n' "$app" >> "$state"
    # Wait for this app's backend and native window, rather than assume a delay.
    for _ in {1..100}; do
      backend=$(ps -o pid= --ppid "$app" | awk 'NR==1 {print $1}' || true)
      [ -z "$backend" ] || break
      kill -0 "$app"
      sleep 0.1
    done
    [ -n "$backend" ]
    printf 'backend=%s\n' "$backend" >> "$state"
    timeout 60 xdotool search --sync --onlyvisible --name '^Assembly$' > "$home/window"
    kill -0 "$backend"
    # Screenshots are window pixels and xdotool clicks are screen pixels, so pin the window at 0,0.
    xdotool windowsize "$(head -1 "$home/window")" 1710 990 windowmove "$(head -1 "$home/window")" 0 0
    trap - EXIT
    echo "DISPLAY=$DISPLAY"
    ;;
  stop) [ -f "$state" ]; . "$state"; stop ;;
  shot) . "$state"; export DISPLAY; "$HOME/.local/bin/assembly-native-ui" shot "${2:?shot PATH}" ;;
  *) echo 'usage: scripts/ui-check.sh start [--ready|--fresh] [--release]|stop|shot PATH' >&2; exit 2 ;;
esac
