#!/usr/bin/env bash
# Stops a systemd user unit with pre-stop stray-PID leak detection and post-stop 0-PID verification.
# Invoked over SSH by dotnet/scripts/workbox.sh stop, or directly in tests with CGROUP_ROOT set.
set -euo pipefail

unit=${1:?usage: cgroup-stop-unit.sh <systemd-user-unit>}
cgroup_root=${CGROUP_ROOT:-/sys/fs/cgroup}
wait_ticks=${CGROUP_STOP_WAIT_TICKS:-25}
wait_interval=${CGROUP_STOP_WAIT_INTERVAL:-0.2}

load_state=$(systemctl --user show -p LoadState --value "$unit" 2>/dev/null || true)
if [ "$load_state" = not-found ] || [ -z "$load_state" ]; then
  echo "Unit $unit not loaded." >&2
  exit 5
fi

collect_cgroup_pids() {
  local rel=$1
  [ -n "$rel" ] || return 0
  case "$rel" in
    /*) ;;
    *) return 0 ;;
  esac
  local dir="${cgroup_root}${rel}"
  [ -d "$dir" ] || return 0
  { find "$dir" -name cgroup.procs -type f -exec cat {} + 2>/dev/null || true; } \
    | awk '/^[0-9]+$/ { print $1 }' \
    | sort -nu
}

describe_pid() {
  local pid=$1 comm args
  comm=$(ps -o comm= -p "$pid" 2>/dev/null | head -n 1 | sed 's/^[[:space:]]*//' || true)
  args=$(ps -o args= -p "$pid" 2>/dev/null | head -n 1 | sed 's/^[[:space:]]*//' || true)
  if [ -n "$comm" ] || [ -n "$args" ]; then
    printf '  pid=%s comm=%s args=%s\n' "$pid" "${comm:-unknown}" "${args:-unknown}"
  else
    printf '  pid=%s (exited)\n' "$pid"
  fi
}

pre_main=$(systemctl --user show -p MainPID --value "$unit" 2>/dev/null || echo 0)
pre_cgroup=$(systemctl --user show -p ControlGroup --value "$unit" 2>/dev/null || true)

stray_pids=()
if [ -n "$pre_cgroup" ]; then
  while IFS= read -r pid; do
    [ -n "$pid" ] || continue
    if [ "$pre_main" != 0 ] && [ "$pid" = "$pre_main" ]; then
      continue
    fi
    stray_pids+=("$pid")
  done < <(collect_cgroup_pids "$pre_cgroup")
fi

if [ "${#stray_pids[@]}" -gt 0 ]; then
  echo "WARNING: stray child PIDs in $unit cgroup before stop:"
  for pid in "${stray_pids[@]}"; do
    describe_pid "$pid"
  done
fi

systemctl --user stop "$unit"

post_active=""
post_cgroup=""
remaining=()
for ((tick = 0; tick <= wait_ticks; tick++)); do
  post_active=$(systemctl --user show -p ActiveState --value "$unit" 2>/dev/null || true)
  post_cgroup=$(systemctl --user show -p ControlGroup --value "$unit" 2>/dev/null || true)
  remaining=()
  while IFS= read -r pid; do
    [ -n "$pid" ] || continue
    remaining+=("$pid")
  done < <(
    {
      collect_cgroup_pids "$post_cgroup"
      if [ -n "$pre_cgroup" ] && [ "$pre_cgroup" != "$post_cgroup" ]; then
        collect_cgroup_pids "$pre_cgroup"
      fi
    } | sort -nu
  )
  if { [ "$post_active" = inactive ] || [ "$post_active" = failed ]; } && [ "${#remaining[@]}" -eq 0 ]; then
    echo "$unit stopped"
    exit 0
  fi
  [ "$tick" -lt "$wait_ticks" ] && sleep "$wait_interval"
done

if [ "${#remaining[@]}" -gt 0 ]; then
  echo "ERROR: $unit still has ${#remaining[@]} lingering PID(s) in cgroup after stop (ActiveState=${post_active:-unknown}):" >&2
  for pid in "${remaining[@]}"; do
    describe_pid "$pid" >&2
  done
else
  echo "ERROR: $unit is not inactive after stop (ActiveState=${post_active:-unknown})" >&2
fi
exit 1
