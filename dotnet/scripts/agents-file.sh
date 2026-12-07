#!/usr/bin/env bash
# dotnet/scripts/agents-file.sh ADAPTERS OUT [LOCAL_ASSETS]
# Installs the latest published platform ACP bundle under ADAPTERS and writes OUT atomically.
# Releases are public and read with curl: Workbox Test runs this with no gh and no GitHub login.
# An explicit local packager output uses the same validation with archive-hash provenance, never a release tag.
# A production remote can't check a signature itself, so the desktop that did names the release and its manifest's hash:
# ASSEMBLY_ADAPTER_TAG and ASSEMBLY_ADAPTER_MANIFEST_SHA256. A manifest that differs stops the install.
set -euo pipefail
adapters=$1 out=$2
local_assets=${3:-}
repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
case "$(uname -s)-$(uname -m)" in
  Darwin-arm64) target=darwin-arm64 ;;
  Darwin-x86_64) target=darwin-x64 ;;
  Linux-x86_64) target=linux-x64 ;;
  *) echo "Unsupported adapter platform: $(uname -s)-$(uname -m)" >&2; exit 1 ;;
esac
asset="assembly-adapters-$target.tar.gz"
manifest_file="assembly-adapters-$target.json"
mkdir -p "$adapters" "$(dirname "$out")"
adapters=$(cd "$adapters" && pwd)
bundle_root="$adapters/bundles"
mkdir -p "$bundle_root"
out_dir=$(cd "$(dirname "$out")" && pwd)
out="$out_dir/$(basename "$out")"
out=$(python3 -I - "$out" <<'PY'
import os, sys
path = os.path.realpath(sys.argv[1])
if not os.path.isdir(os.path.dirname(path)):
    raise ValueError("agents file physical parent is unavailable")
print(path)
PY
)
antigravity_cli=$(command -v agy || true)
if [[ -z "$antigravity_cli" && -n "${HOME:-}" && -x "$HOME/.local/bin/agy" ]]; then
  antigravity_cli="$HOME/.local/bin/agy"
fi
claude_cli=$(command -v claude || true)
if [[ -z "$claude_cli" && -n "${HOME:-}" && -x "$HOME/.local/bin/claude" ]]; then
  claude_cli="$HOME/.local/bin/claude"
fi
codex_cli=$(command -v codex || true)
if [[ -z "$codex_cli" && -n "${HOME:-}" && -x "$HOME/.local/bin/codex" ]]; then
  codex_cli="$HOME/.local/bin/codex"
fi
muse_cli=$(command -v muse || true)
if [[ -z "$muse_cli" ]]; then
  for candidate in "${HOME:+$HOME/.local/bin/muse}" "/opt/homebrew/bin/muse" "/usr/local/bin/muse"; do
    if [[ -n "$candidate" && -x "$candidate" ]]; then
      muse_cli="$candidate"
      break
    fi
  done
fi

# Resolve user-space managed Node LTS under <appHome>/runtimes/node/ first if >= 20 or when system node is missing / < 20.
resolve_node() {
  local cand
  if [[ -n "${ASSEMBLY_NODE:-}" && -x "${ASSEMBLY_NODE}" ]]; then
    printf '%s' "$ASSEMBLY_NODE"
    return 0
  fi
  local runtime_root="${ASSEMBLY_RUNTIME_ROOT:-$(dirname "$adapters")}"
  local managed_current="$runtime_root/runtimes/node/current/bin/node"
  if [[ -x "$managed_current" ]]; then
    printf '%s' "$managed_current"
    return 0
  fi
  if [[ -d "$runtime_root/runtimes/node" ]]; then
    for cand in "$runtime_root"/runtimes/node/*/bin/node; do
      if [[ -x "$cand" ]]; then
        printf '%s' "$cand"
        return 0
      fi
    done
  fi
  for cand in "$(command -v node || true)" "/opt/homebrew/bin/node" "/usr/local/bin/node" "${HOME:+$HOME/.local/bin/node}"; do
    if [[ -n "$cand" && -x "$cand" ]]; then
      local ver major
      ver=$("$cand" -v 2>/dev/null || true)
      if [[ "$ver" =~ ^v([0-9]+)\. ]]; then
        major=${BASH_REMATCH[1]}
        if [[ "$major" -ge 20 ]]; then
          printf '%s' "$cand"
          return 0
        fi
      elif [[ -z "$ver" ]]; then
        # Accept stub binaries in test fixtures that emit no -v string.
        printf '%s' "$cand"
        return 0
      fi
    fi
  done
  return 1
}

node_cli=$(resolve_node || true)
# A launch that found an adapter missing asks only for a repair. When the entries this installer writes can all
# still start, the missing one is not this installer's to put right, so nothing is fetched and the file is left alone.
if [[ "${ASSEMBLY_REPAIR_ONLY:-}" == 1 ]] && ASSEMBLY_ANTIGRAVITY=$antigravity_cli ASSEMBLY_MUSE=$muse_cli python3 -I - "$out" <<'PY' 2>/dev/null
import json, os, sys
agents = {agent["id"]: agent for agent in json.load(open(sys.argv[1], encoding="utf-8"))}
want_env = os.environ.get("ASSEMBLY_WANT_PROVIDERS")
if want_env is None:
    if not any(name in agents for name in ("claude", "codex", "antigravity", "muse")):
        sys.exit(1)
    for name in ("claude", "codex"):
        agent = agents.get(name)
        if agent is None: continue
        command, entry = agent.get("command", ""), (agent.get("args") or [""])[0]
        if not os.path.isfile(entry) or (os.path.isabs(command) and not os.path.exists(command)): sys.exit(1)
    if os.environ.get("ASSEMBLY_ANTIGRAVITY"):
        agy = agents.get("antigravity")
        if agy is not None and not os.path.exists(agy.get("command", "")): sys.exit(1)
    if os.environ.get("ASSEMBLY_MUSE"):
        muse = agents.get("muse")
        if muse is not None and not os.path.exists(muse.get("command", "")): sys.exit(1)
else:
    for name in ("claude", "codex"):
        agent = agents.get(name)
        if agent is not None:
            command, entry = agent.get("command", ""), (agent.get("args") or [""])[0]
            if not os.path.isfile(entry) or (os.path.isabs(command) and not os.path.exists(command)): sys.exit(1)
    if "antigravity" in agents:
        agy = agents.get("antigravity")
        if not agy or not os.path.exists(agy.get("command", "")): sys.exit(1)
    if "muse" in agents:
        muse = agents.get("muse")
        if not muse or not os.path.exists(muse.get("command", "")): sys.exit(1)
PY
then
  exit 0
fi

# When ASSEMBLY_WANT_PROVIDERS is explicitly set and zero Node-hosted ACP adapters are needed (e.g. clean bootstrap with
# no CLI installed, or only built-in CLI providers like agy), materialize agents.json without downloading Node bundles or needing node.
if [[ "${ASSEMBLY_WANT_PROVIDERS+x}" == "x" ]]; then
  if ASSEMBLY_CLAUDE=$claude_cli ASSEMBLY_CODEX=$codex_cli ASSEMBLY_ANTIGRAVITY=$antigravity_cli \
     ASSEMBLY_MUSE=$muse_cli ASSEMBLY_PINNED_BUNDLES=${ASSEMBLY_PINNED_BUNDLES:-} \
     python3 -I - "$out" "$bundle_root" <<'PY'
import fcntl, hashlib, json, os, shutil, sys, tempfile
out, root = sys.argv[1], os.path.realpath(sys.argv[2])
want_raw = os.environ.get("ASSEMBLY_WANT_PROVIDERS", "")
if want_raw == "detected":
    want = set()
    if os.environ.get("ASSEMBLY_CLAUDE"): want.add("claude")
    if os.environ.get("ASSEMBLY_CODEX"): want.add("codex")
    if os.environ.get("ASSEMBLY_ANTIGRAVITY"): want.add("antigravity")
    if os.environ.get("ASSEMBLY_MUSE"): want.add("muse")
else:
    want = {item.strip() for item in want_raw.split(",") if item.strip()}

lock = os.open(out + ".lock", os.O_CREAT | os.O_RDWR, 0o600)
temporary = None
try:
    try: fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError: sys.exit("agents file unavailable: writer busy")
    try:
        with open(out, "rb") as src: original = src.read()
    except FileNotFoundError:
        original = None
    revision = hashlib.sha256(original).hexdigest() if original is not None else None
    current = json.loads(original) if original is not None else []
    if not isinstance(current, list) or any(not isinstance(a, dict) or not isinstance(a.get("id"), str) for a in current):
        raise ValueError("invalid current agents file")
    prior_ids = {a["id"] for a in current}
    effective = prior_ids | want
    if "claude" in effective or "codex" in effective:
        sys.exit(42)
    generated = {}
    for bid, bname, benv in (("antigravity", "Antigravity", "ASSEMBLY_ANTIGRAVITY"), ("muse", "Muse", "ASSEMBLY_MUSE")):
        if bid in effective:
            old = next((a for a in current if a.get("id") == bid), None)
            old_cli = old.get("cli") if old else None
            old_cmd = old.get("command") if old else None
            if os.environ.get("ASSEMBLY_MANAGED_CLIS") == "1":
                bcli = os.environ.get(benv)
                if not bcli:
                    raise ValueError("managed provider CLI is unavailable")
            else:
                bcli = old_cli or os.environ.get(benv) or old_cmd
            if bcli:
                old_env = old.get("env") if old else None
                if old_env is None: old_env = {}
                if not isinstance(old_env, dict): raise ValueError("invalid configured provider environment")
                entry = {"id": bid, "vendorFamily": bid, "name": bname, "command": bcli, "args": ["acp"], "env": dict(old_env), "cli": bcli}
                if old:
                    for k, v in old.items():
                        if k not in {"id", "vendorFamily", "name", "command", "args", "env", "cli"}:
                            entry[k] = v
                    if old_cli is None and not os.environ.get(benv):
                        entry.pop("cli", None)
                generated[bid] = entry
    agents = [generated.get(a["id"], a) for a in current]
    for k, v in generated.items():
        if k not in prior_ids:
            agents.append(v)
    encoded = (json.dumps(agents, indent=2) + "\n").encode("utf-8")
    descriptor, temporary = tempfile.mkstemp(prefix="." + os.path.basename(out) + ".tmp.", dir=os.path.dirname(out))
    with os.fdopen(descriptor, "wb") as output:
        output.write(encoded); output.flush(); os.fsync(output.fileno())
    latest = None
    try:
        with open(out, "rb") as src: latest = src.read()
    except FileNotFoundError:
        pass
    if revision != (hashlib.sha256(latest).hexdigest() if latest is not None else None):
        raise ValueError("agents file changed before publication")
    os.replace(temporary, out); temporary = None
finally:
    if temporary is not None: os.unlink(temporary)
    os.close(lock)
PY
  then
    exit 0
  else
    rc=$?
    [[ "$rc" -eq 42 ]] || exit "$rc"
  fi
fi
work=$(mktemp -d "$bundle_root/.install.XXXXXX")
descriptor_tmp=
published_bundle=
remove_published_bundle=
cleanup() {
  rm -rf "$work"
  [ -z "$descriptor_tmp" ] || rm -f "$descriptor_tmp"
  [ -z "$remove_published_bundle" ] || rm -rf "$remove_published_bundle"
}
trap cleanup EXIT

# The descriptor itself identifies the active immutable bundle. Validate its exact Claude and Codex paths
# against the bundle manifest and installed package versions before allowing it to serve as an offline cache.
cache_state=$(python3 -I - "$out" "$bundle_root" "$target" <<'PY' 2>/dev/null || true
import json, os, re, sys
out, root, target = sys.argv[1:]
try:
    agents = {a["id"]: a for a in json.load(open(out, encoding="utf-8"))}
    claude, codex = agents["claude"], agents["codex"]
    claude_entry = claude["args"][0]
    bundle = claude_entry.split("/node_modules/")[0]
    root = os.path.realpath(root)
    bundle_real = os.path.realpath(bundle)
    if os.path.commonpath([root, bundle_real]) != root or claude_entry != os.path.join(bundle_real, "node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js"):
        raise ValueError("Claude entry is outside the adapters bundle cache")
    expected_codex = os.path.join(bundle_real, "node_modules/@agentclientprotocol/codex-acp/dist/index.js")
    if codex["args"][0] != expected_codex:
        raise ValueError("Codex entry does not match the cached bundle")
    manifest = json.load(open(os.path.join(bundle_real, "provider-manifest.json"), encoding="utf-8"))
    tag = open(os.path.join(bundle_real, "provider-tag"), encoding="utf-8").read().strip()
    published = re.fullmatch(r"assembly-providers-[0-9]+-[0-9]+", tag)
    local = re.fullmatch(r"local-sha256-[0-9a-f]{64}", tag)
    if not (published or local) or manifest.get("target") != target:
        raise ValueError("Cached provider identity is invalid")
    if local and tag != "local-sha256-" + manifest.get("archive", {}).get("sha256", ""):
        raise ValueError("Cached local archive identity is invalid")
    if manifest.get("schemaVersion") != 1 or manifest.get("entrypoints", {}).get("claude-agent-acp") != "node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js":
        raise ValueError("Cached manifest is invalid")
    if manifest.get("entrypoints", {}).get("codex-acp") != "node_modules/@agentclientprotocol/codex-acp/dist/index.js":
        raise ValueError("Cached Codex manifest entry is invalid")
    versions = manifest["versions"]
    for name in ("claude-agent-acp", "codex-acp"):
        smoke = manifest.get("smoke", {}).get(name, {})
        if smoke.get("protocolVersion") != 2 or smoke.get("info", {}).get("version") != versions[name] or smoke.get("canSteer") is not True:
            raise ValueError("Cached smoke proof is invalid")
    if not re.fullmatch(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)", versions["claude-agent-acp"]):
        raise ValueError("Cached Claude version is invalid")
    if not re.fullmatch(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)", versions["codex-acp"]):
        raise ValueError("Cached Codex version is invalid")
    for relative, package, version in [
        ("package.json", None, None),
        ("package-lock.json", None, None),
        ("node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js", "claude-agent-acp", versions["claude-agent-acp"]),
        ("node_modules/@agentclientprotocol/codex-acp/dist/index.js", "codex-acp", versions["codex-acp"]),
    ]:
        path = os.path.join(bundle_real, relative)
        if not os.path.isfile(path): raise ValueError("Cached bundle file is missing: " + relative)
        if package:
            metadata = json.load(open(os.path.join(bundle_real, "node_modules/@agentclientprotocol", package, "package.json"), encoding="utf-8"))
            if metadata.get("version") != version: raise ValueError("Cached package version mismatch: " + package)
    print(tag + "\t" + bundle_real)
except Exception:
    sys.exit(1)
PY
)
active_tag= active_bundle=
if [[ -n "$cache_state" ]]; then IFS=$'\t' read -r active_tag active_bundle <<<"$cache_state"; fi

# Node and curl lead with the cause; the end of a Node stack dump is only punctuation.
first_error() { grep -m1 -E 'Error:|^curl:' "$1" || grep -m1 . "$1" || echo "no error output"; }
cached_fallback() {
  local reason=$1
  if [[ -n "$active_bundle" ]]; then
    echo "adapter update unavailable ($reason); retaining validated cached bundle $active_tag" >&2
    exit 0
  fi
  echo "adapter update unavailable ($reason), and no valid cached bundle exists" >&2
  exit 1
}

if [[ "${ASSEMBLY_KEEP_CURRENT_ADAPTERS:-}" == 1 && -n "$active_bundle" ]]; then
  tag=$active_tag
elif [[ -n "$local_assets" ]]; then
  if ! local_assets=$(cd "$local_assets" && pwd); then cached_fallback "local assets directory unavailable"; fi
  if ! tag=$(python3 -I - "$local_assets/$asset" <<'PY' 2>"$work/provider-selection.err"
import hashlib, sys
digest = hashlib.sha256()
with open(sys.argv[1], "rb") as archive:
    while chunk := archive.read(1 << 20):
        digest.update(chunk)
print("local-sha256-" + digest.hexdigest())
PY
  ); then cached_fallback "$(tail -1 "$work/provider-selection.err")"; fi
elif [[ -n "${ASSEMBLY_ADAPTER_TAG:-}" ]]; then
  tag=$ASSEMBLY_ADAPTER_TAG
elif ! tag=$(node "$repo/scripts/package-adapters.ts" provider-tag "$target" 2>"$work/provider-selection.err"); then
  cached_fallback "$(first_error "$work/provider-selection.err")"
fi
require_signed_manifest() {
  [[ -z "${ASSEMBLY_ADAPTER_MANIFEST_SHA256:-}" ]] && return 0
  local actual_sha
  actual_sha=$(python3 -I - "$1" <<'PY'
import hashlib, sys
digest = hashlib.sha256()
with open(sys.argv[1], "rb") as source:
    while chunk := source.read(1 << 20):
        digest.update(chunk)
print(digest.hexdigest())
PY
  )
  if [[ "$actual_sha" != "$ASSEMBLY_ADAPTER_MANIFEST_SHA256" ]]; then
    echo "adapter manifest for $tag does not match its signature" >&2
    exit 1
  fi
}
if [[ "$tag" == "$active_tag" ]]; then
  require_signed_manifest "$active_bundle/provider-manifest.json"
  bundle=$active_bundle
else
  download="$work/download"
  stage="$work/bundle"
  mkdir "$download" "$stage"
  if [[ -n "$local_assets" ]]; then
    if ! cp "$local_assets/$manifest_file" "$download/" 2>"$work/provider-download.err"; then
      cached_fallback "$(tail -1 "$work/provider-download.err")"
    fi
  else
    release_url="https://github.com/jcoble/Assembly/releases/download/$tag"
    if ! curl -fsSL --connect-timeout 10 -o "$download/$manifest_file" "$release_url/$manifest_file" 2>"$work/provider-download.err"; then
      cached_fallback "$(first_error "$work/provider-download.err")"
    fi
  fi
  require_signed_manifest "$download/$manifest_file"
  # Validate manifest metadata, versions and ACP v2 smoke proof BEFORE downloading the large archive.
  if ! expected_sha=$(python3 -I - "$download/$manifest_file" "$target" "$tag" <<'PY' 2>"$work/manifest.err"
import json, re, sys
manifest_path, target, tag = sys.argv[1:]
manifest = json.load(open(manifest_path, encoding="utf-8"))
expected_archive = "assembly-adapters-" + target + ".tar.gz"
if manifest.get("schemaVersion") != 1 or manifest.get("target") != target or manifest.get("archive", {}).get("file") != expected_archive:
    raise ValueError("provider manifest target mismatch")
entries = manifest.get("entrypoints", {})
if entries.get("claude-agent-acp") != "node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js" or entries.get("codex-acp") != "node_modules/@agentclientprotocol/codex-acp/dist/index.js":
    raise ValueError("provider manifest entrypoint mismatch")
versions = manifest.get("versions", {})
for name in ("claude-agent-acp", "codex-acp"):
    if not isinstance(versions.get(name), str) or not re.fullmatch(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)", versions[name]):
        raise ValueError("provider manifest has invalid version: " + name)
    smoke = manifest.get("smoke", {}).get(name, {})
    if smoke.get("protocolVersion") != 2 or smoke.get("info", {}).get("version") != versions[name] or smoke.get("canSteer") is not True:
        raise ValueError(
            f"provider manifest has invalid smoke proof: {name} "
            f"(protocolVersion={smoke.get('protocolVersion')!r}, version={smoke.get('info', {}).get('version')!r}, "
            f"expectedVersion={versions[name]!r}, canSteer={smoke.get('canSteer')!r})"
        )
sha = manifest.get("archive", {}).get("sha256")
if not isinstance(sha, str) or not re.fullmatch(r"[0-9a-f]{64}", sha):
    raise ValueError("provider manifest has invalid archive checksum")
print(sha)
PY
  ); then
    cached_fallback "$(tail -1 "$work/manifest.err")"
  fi
  if [[ -n "$local_assets" ]]; then
    if ! cp "$local_assets/$asset" "$download/" 2>"$work/provider-download.err"; then
      cached_fallback "$(tail -1 "$work/provider-download.err")"
    fi
  else
    if ! curl -fsSL --connect-timeout 10 -o "$download/$asset" "$release_url/$asset" 2>"$work/provider-download.err"; then
      cached_fallback "$(first_error "$work/provider-download.err")"
    fi
  fi
  if ! python3 -I - "$download/$asset" "$expected_sha" "$tag" <<'PY' 2>"$work/manifest.err"
import hashlib, sys
archive_path, expected_sha, tag = sys.argv[1:]
checksum = hashlib.sha256(open(archive_path, "rb").read()).hexdigest()
if expected_sha != checksum:
    raise ValueError("provider archive checksum mismatch")
if tag.startswith("local-sha256-") and tag != "local-sha256-" + checksum:
    raise ValueError("local provider archive changed during staging")
PY
  then
    cached_fallback "$(tail -1 "$work/manifest.err")"
  fi
  if ! tar -tzf "$download/$asset" >"$work/archive-members" 2>"$work/archive.err"; then
    cached_fallback "$(tail -1 "$work/archive.err")"
  fi
  if ! python3 -I - "$work/archive-members" <<'PY'
import sys
members = [line.strip().rstrip("/") for line in open(sys.argv[1], encoding="utf-8")]
if any(name.startswith("/") or ".." in name.split("/") for name in members):
    raise ValueError("provider archive contains an unsafe path")
required = ["package.json", "package-lock.json",
            "node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js",
            "node_modules/@agentclientprotocol/codex-acp/dist/index.js"]
missing = [name for name in required if name not in members]
if missing: raise ValueError("provider archive is missing required entries: " + ", ".join(missing))
PY
  then
    cached_fallback "provider archive entry validation failed"
  fi
  if ! tar -xzf "$download/$asset" -C "$stage" 2>"$work/extract.err"; then
    cached_fallback "$(tail -1 "$work/extract.err")"
  fi
  cp "$download/$manifest_file" "$stage/provider-manifest.json"
  printf '%s\n' "$tag" >"$stage/provider-tag"
  if ! python3 -I - "$stage" "$target" <<'PY'
import json, os, re, sys
bundle, target = sys.argv[1:]
manifest = json.load(open(os.path.join(bundle, "provider-manifest.json"), encoding="utf-8"))
if manifest.get("target") != target: raise ValueError("staged bundle target mismatch")
versions = manifest["versions"]
for relative, package in [
    ("package.json", None), ("package-lock.json", None),
    ("node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js", "claude-agent-acp"),
    ("node_modules/@agentclientprotocol/codex-acp/dist/index.js", "codex-acp"),
]:
    path = os.path.join(bundle, relative)
    if not os.path.isfile(path): raise ValueError("staged bundle is missing " + relative)
    if package:
        metadata = json.load(open(os.path.join(bundle, "node_modules/@agentclientprotocol", package, "package.json"), encoding="utf-8"))
        if metadata.get("version") != versions[package]: raise ValueError("staged version mismatch: " + package)
PY
  then
    cached_fallback "staged bundle validation failed"
  fi
  stage_id=${work##*/}
  stage_id=${stage_id#.install.}
  final_bundle="$bundle_root/$tag-$stage_id"
  bundle=$final_bundle
fi

# Downloads and bundle validation above do not hold the descriptor writer lock.
# The permanent physical-file sidecar is shared with the runtime settings writer.
if [[ -z "$node_cli" ]]; then
  echo "Node.js 20 or newer is required for ACP adapters (or install Assembly's managed Node runtime)." >&2
  exit 1
fi
ASSEMBLY_NODE=$node_cli ASSEMBLY_CLAUDE=$claude_cli ASSEMBLY_CODEX=$codex_cli \
  ASSEMBLY_ANTIGRAVITY=$antigravity_cli ASSEMBLY_MUSE=$muse_cli \
  ASSEMBLY_PINNED_BUNDLES=${ASSEMBLY_PINNED_BUNDLES:-} \
  ASSEMBLY_ADAPTERS=$bundle ASSEMBLY_USER_MCP=${ASSEMBLY_USER_MCP:-off} \
  ASSEMBLY_CLAUDEAI_MCP=${ASSEMBLY_CLAUDEAI_MCP:-off} python3 -I - "$out" "$bundle_root" "$bundle" "${stage:-}" "${final_bundle:-}" <<'PY'
import fcntl, hashlib, json, os, re, shutil, sys, tempfile
try:
    import tomllib
except ModuleNotFoundError:
    tomllib = None

class TOMLDecodeError(ValueError):
    pass

def read_codex_mcp_server_names(path):
    if not os.path.exists(path):
        return []
    if tomllib is not None:
        with open(path, "rb") as source:
            config = tomllib.load(source)
        servers = config.get("mcp_servers", {})
        return sorted(servers) if isinstance(servers, dict) else []
    # macOS ships /usr/bin/python3 3.9 (before stdlib tomllib in 3.11); parse [mcp_servers.<name>] directly.
    names = set()
    in_multiline = None
    in_mcp_servers = False
    key_pat = r'(?:"((?:\\.|[^"\\])+)"|\'([^\']+)\'|([A-Za-z0-9_-]+))'
    with open(path, "r", encoding="utf-8") as source:
        for raw_line in source:
            line = raw_line.strip()
            if in_multiline:
                if in_multiline in line:
                    in_multiline = None
                continue
            if not line or line.startswith("#"):
                continue
            for delim in ('"""', "'''"):
                if line.count(delim) % 2 == 1:
                    in_multiline = delim
                    break
            if in_multiline:
                continue
            if line.startswith("["):
                double = line.startswith("[[")
                close = "]]" if double else "]"
                body = line[2:] if double else line[1:]
                in_q = None
                esc = False
                end_idx = -1
                for i, ch in enumerate(body):
                    if in_q == '"':
                        if esc:
                            esc = False
                        elif ch == "\\":
                            esc = True
                        elif ch == '"':
                            in_q = None
                    elif in_q == "'":
                        if ch == "'":
                            in_q = None
                    else:
                        if ch in ('"', "'"):
                            in_q = ch
                        elif ch == "#":
                            break
                        elif body.startswith(close, i):
                            end_idx = i
                            break
                if end_idx < 0:
                    raise TOMLDecodeError(f"Unclosed TOML table header: {line}")
                header = body[:end_idx].strip()
                in_mcp_servers = header == "mcp_servers"
                m = re.match(r"^mcp_servers\s*\.\s*" + key_pat, header)
                if m:
                    names.add(json.loads('"' + m.group(1) + '"') if m.group(1) is not None else (m.group(2) if m.group(2) is not None else m.group(3)))
            elif in_mcp_servers:
                m = re.match(r"^" + key_pat + r"\s*(?:\.|=)", line)
                if m:
                    names.add(json.loads('"' + m.group(1) + '"') if m.group(1) is not None else (m.group(2) if m.group(2) is not None else m.group(3)))
            else:
                m = re.match(r"^mcp_servers\s*\.\s*" + key_pat + r"\s*(?:\.|=)", line)
                if m:
                    names.add(json.loads('"' + m.group(1) + '"') if m.group(1) is not None else (m.group(2) if m.group(2) is not None else m.group(3)))
    return sorted(names)
out, root, bundle, stage, final_bundle = sys.argv[1:]
root = os.path.realpath(root)
lock = os.open(out + ".lock", os.O_CREAT | os.O_RDWR, 0o600)
temporary = None
moved = published = False
try:
    try: fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError: sys.exit("agents file unavailable: writer busy")
    def read_source():
        try:
            with open(out, "rb") as source: return source.read()
        except FileNotFoundError: return None
    original = read_source()
    revision = hashlib.sha256(original).hexdigest() if original is not None else None
    current = json.loads(original) if original is not None else []
    if not isinstance(current, list) or any(not isinstance(a, dict) or not isinstance(a.get("id"), str) for a in current):
        raise ValueError("invalid current agents file")
    prior = {a["id"]: a for a in current}
    if len(prior) != len(current): raise ValueError("duplicate configured provider identity")
    old_codex_env = prior.get("codex", {}).get("env")
    if old_codex_env is None: old_codex_env = {}
    if not isinstance(old_codex_env, dict): raise ValueError("invalid configured provider environment")
    codex = {"model": "gpt-5.6-luna", "tools": {"update_plan": {"enabled": True}}}
    if os.environ["ASSEMBLY_USER_MCP"] == "off":
        codex_home = old_codex_env.get("CODEX_HOME") if "CODEX_HOME" in old_codex_env else os.environ.get("CODEX_HOME")
        if codex_home is None and "CODEX_HOME" not in old_codex_env:
            codex_home = os.path.expanduser("~/.codex")
        elif codex_home == "":
            raise ValueError("CODEX_HOME must not be empty when configured")
        if not isinstance(codex_home, str): raise ValueError("invalid configured provider home")
        path = os.path.join(codex_home, "config.toml")
        codex["mcp_servers"] = {name: {"enabled": False} for name in read_codex_mcp_server_names(path)}
    claude_env = {"CLAUDE_CODE_ENABLE_TODO_TOOLS": "1", "CLAUDE_CODE_ENTRYPOINT": "assembly"}
    if os.environ["ASSEMBLY_CLAUDEAI_MCP"] == "off": claude_env["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false"
    node, adapters = os.environ["ASSEMBLY_NODE"], os.environ["ASSEMBLY_ADAPTERS"]
    want_env = os.environ.get("ASSEMBLY_WANT_PROVIDERS")
    if want_env is None:
        want = None
    elif want_env == "detected":
        want = set()
        if os.environ.get("ASSEMBLY_CLAUDE"): want.add("claude")
        if os.environ.get("ASSEMBLY_CODEX"): want.add("codex")
        if os.environ.get("ASSEMBLY_ANTIGRAVITY"): want.add("antigravity")
        if os.environ.get("ASSEMBLY_MUSE"): want.add("muse")
    else:
        want = {item.strip() for item in want_env.split(",") if item.strip()}
    def include_builtin(name):
        return want is None or name in prior or name in want
    generated = []
    if (antigravity := os.environ.get("ASSEMBLY_ANTIGRAVITY")) and include_builtin("antigravity"):
        generated.append(
            {"id": "antigravity", "vendorFamily": "antigravity", "name": "Antigravity", "command": antigravity,
             "args": ["acp"], "env": {}, "cli": antigravity}
        )
    if include_builtin("claude"):
        generated.append(
            {"id": "claude", "vendorFamily": "claude", "name": "Claude Code", "command": node,
             "args": [os.path.join(adapters, "node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js")], "env": claude_env}
        )
    if include_builtin("codex"):
        generated.append(
            {"id": "codex", "vendorFamily": "codex", "name": "Codex", "command": node,
             "args": [os.path.join(adapters, "node_modules/@agentclientprotocol/codex-acp/dist/index.js")], "env": {"CODEX_CONFIG": json.dumps(codex)}}
        )
    if (muse := os.environ.get("ASSEMBLY_MUSE")) and include_builtin("muse"):
        generated.append(
            {"id": "muse", "vendorFamily": "muse", "name": "Muse", "command": muse,
             "args": ["acp"], "env": {}, "cli": muse}
        )
    installer_fields = {"id", "vendorFamily", "name", "command", "args", "env"}
    installer_env = {
        "antigravity": set(),
        "codex": {"CODEX_CONFIG"},
        "claude": {"CLAUDE_CODE_ENABLE_TODO_TOOLS", "CLAUDE_CODE_ENTRYPOINT", "ENABLE_CLAUDEAI_MCP_SERVERS"},
        "muse": set(),
    }
    for agent in generated:
        old = prior.get(agent["id"])
        if old is None:
            if cli := os.environ.get(f"ASSEMBLY_{agent['id'].upper()}"): agent["cli"] = cli
            continue
        old_env = old.get("env")
        if old_env is None: old_env = {}
        if not isinstance(old_env, dict): raise ValueError("invalid configured provider environment")
        agent["env"] = {**{key: value for key, value in old_env.items() if key not in installer_env[agent["id"]]}, **agent["env"]}
        # AIR belonged to the patched Codex adapter. The stock one has no such field, so an older file's is not carried over.
        retired = {"air"} if agent["id"] == "codex" else set()
        agent.update({key: value for key, value in old.items() if key not in installer_fields | retired})
    if os.environ.get("ASSEMBLY_MANAGED_CLIS") == "1":
        for agent in generated:
            cli = os.environ.get(f"ASSEMBLY_{agent['id'].upper()}")
            if not cli: raise ValueError("managed provider CLI is unavailable")
            agent["cli"] = cli
            if agent["id"] in ("antigravity", "muse"):
                agent["command"] = cli
    else:
        for agent in generated:
            if agent["id"] in ("antigravity", "muse") and agent.get("cli"):
                agent["command"] = agent["cli"]
    generated_by_id = {a["id"]: a for a in generated}
    agents = [generated_by_id.get(a["id"], a) for a in current]
    agents.extend(a for a in generated if a["id"] not in prior)
    encoded = (json.dumps(agents, indent=2) + "\n").encode("utf-8")
    validated = {a["id"]: a for a in json.loads(encoded)}
    for name, relative in [("claude", "node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js"), ("codex", "node_modules/@agentclientprotocol/codex-acp/dist/index.js")]:
        if name in validated and name in generated_by_id:
            if validated[name]["args"] != [os.path.join(bundle, relative)]: raise ValueError("descriptor entry mismatch")
            if not os.path.isfile(os.path.join(stage if final_bundle else bundle, relative)): raise ValueError("validated bundle is unavailable")
    descriptor, temporary = tempfile.mkstemp(prefix="." + os.path.basename(out) + ".tmp.", dir=os.path.dirname(out))
    with os.fdopen(descriptor, "wb") as output:
        output.write(encoded); output.flush(); os.fsync(output.fileno())
    latest = read_source()
    if revision != (hashlib.sha256(latest).hexdigest() if latest is not None else None):
        raise ValueError("agents file changed before publication")
    if final_bundle:
        os.rename(stage, final_bundle); moved = True
    os.replace(temporary, out); temporary = None; published = True
    directory = os.open(os.path.dirname(out), os.O_RDONLY)
    try: os.fsync(directory)
    finally: os.close(directory)
    # Retain all bundles referenced by either descriptor or pinned live adapter PIDs, including unrelated providers.
    keep = {os.path.realpath(bundle)}
    def pin_path(value):
        if not isinstance(value, str) or not value: return
        relative = os.path.relpath(os.path.realpath(value), root)
        first = relative.split(os.sep)[0]
        if first not in (".", ".."): keep.add(os.path.join(root, first))
    for agent in current + agents:
        for value in [agent.get("command"), *(agent.get("args") or [])]:
            pin_path(value)
    for raw_pin in os.environ.get("ASSEMBLY_PINNED_BUNDLES", "").replace("\n", os.pathsep).split(os.pathsep):
        pin_path(raw_pin.strip())
    for name in os.listdir(root):
        old = os.path.join(root, name)
        if name.startswith(("assembly-providers-", "local-sha256-")) and os.path.isdir(old) and not os.path.islink(old) and old not in keep:
            try: shutil.rmtree(old)
            except OSError: print("could not remove inactive adapter bundle", file=sys.stderr)
finally:
    if temporary is not None: os.unlink(temporary)
    if moved and not published: shutil.rmtree(final_bundle)
    os.close(lock)
PY
