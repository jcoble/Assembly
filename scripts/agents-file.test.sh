#!/usr/bin/env bash
# Tests agents-file's release selection, offline cache, atomic replacement, and generated agent descriptors.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/home/.codex" "$tmp/bin" "$tmp/releases"
printf '[mcp_servers.alpha]\ncommand = "alpha"\n\n[plugins."beta@market"]\nenabled = true\n' >"$tmp/home/.codex/config.toml"
ln -s "$(command -v node)" "$tmp/bin/node"
printf '#!/bin/sh\n' >"$tmp/bin/claude"
chmod +x "$tmp/bin/claude"

make_asset() {
  local tag=$1 claude_version=$2 codex_version=$3 marker=$4 obsolete=${5:-no} truncate=${6:-no}
  local folder="$tmp/releases/$tag" bundle="$tmp/bundle-$tag" target=linux-x64
  mkdir -p "$folder" "$bundle/node_modules/@agentclientprotocol/claude-agent-acp/dist" \
    "$bundle/node_modules/@agentclientprotocol/codex-acp/dist"
  echo '{"private":true}' >"$bundle/package.json"
  echo '{"lockfileVersion":3}' >"$bundle/package-lock.json"
  [[ "$obsolete" != yes ]] || echo old-only >"$bundle/obsolete-upstream-file.txt"
  for pair in "claude-agent-acp $claude_version" "codex-acp $codex_version"; do
    read -r name version <<<"$pair"
    echo "{\"version\":\"$version\"}" >"$bundle/node_modules/@agentclientprotocol/$name/package.json"
    echo "// $marker $name" >"$bundle/node_modules/@agentclientprotocol/$name/dist/index.js"
  done
  local members=(package.json package-lock.json node_modules)
  [[ "$obsolete" != yes ]] || members+=(obsolete-upstream-file.txt)
  tar -czf "$folder/assembly-adapters-$target.tar.gz" -C "$bundle" "${members[@]}"
  if [[ "$truncate" == yes ]]; then
    head -c 64 "$folder/assembly-adapters-$target.tar.gz" >"$folder/truncated.tar.gz"
    mv "$folder/truncated.tar.gz" "$folder/assembly-adapters-$target.tar.gz"
  fi
  local checksum
  checksum=$(sha256sum "$folder/assembly-adapters-$target.tar.gz" | cut -d' ' -f1)
  python3 - "$folder/assembly-adapters-$target.json" "$target" "$claude_version" "$codex_version" "$checksum" <<'PY'
import json, sys
path, target, claude, codex, checksum = sys.argv[1:]
versions = {"claude-agent-acp": claude, "codex-acp": codex}
manifest = {
    "schemaVersion": 1, "target": target, "versions": versions,
    "entrypoints": {"claude-agent-acp": "node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js", "codex-acp": "node_modules/@agentclientprotocol/codex-acp/dist/index.js"},
    "archive": {"file": "assembly-adapters-" + target + ".tar.gz", "sha256": checksum},
    "smoke": {name: {"protocolVersion": 2, "info": {"version": version}, "canSteer": True} for name, version in versions.items()},
}
json.dump(manifest, open(path, "w"))
PY
}

make_asset assembly-providers-201-1 0.99.0 2.4.0 prior yes
make_asset assembly-providers-202-1 0.99.1 2.5.0 selected yes
make_asset assembly-providers-203-1 0.99.2 2.5.1 incomplete no
make_asset assembly-providers-206-1 0.99.3 2.5.2 corrupt no yes
make_asset assembly-providers-207-1 0.99.4 2.5.3 malformed no
make_asset assembly-providers-208-1 0.99.5 2.5.4 replacement no
make_asset assembly-providers-209-1 0.99.6 2.5.5 download-failure no
cat >"$tmp/releases.json" <<'JSON'
[
 {"tagName":"assembly-app-2026.11","isLatest":true,"isDraft":false,"isPrerelease":false,"publishedAt":"2026-11-07T00:00:00Z","assets":[]},
 {"tagName":"assembly-providers-201-1","isLatest":false,"isDraft":false,"isPrerelease":false,"publishedAt":"2026-11-01T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]},
 {"tagName":"assembly-providers-202-1","isLatest":false,"isDraft":false,"isPrerelease":false,"publishedAt":"2026-11-02T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]},
 {"tagName":"assembly-providers-203-1","isLatest":false,"isDraft":false,"isPrerelease":false,"publishedAt":"2026-11-06T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz"]},
 {"tagName":"assembly-providers-204-1","isLatest":false,"isDraft":true,"isPrerelease":false,"publishedAt":"2026-11-08T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]},
 {"tagName":"assembly-providers-205-1","isLatest":false,"isDraft":false,"isPrerelease":true,"publishedAt":"2026-11-09T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]}
]
JSON
cat >"$tmp/bin/curl" <<'JS'
#!/usr/bin/env node
const fs = require("node:fs"), path = require("node:path");
const args = process.argv.slice(2), url = args.at(-1);
const releases = JSON.parse(fs.readFileSync(process.env.FAKE_RELEASES_FILE, "utf8"));
const calls = process.env.FAKE_CURL_CALLS;
const log = value => calls && fs.appendFileSync(calls, JSON.stringify(value) + "\n");
const download = url.match(/^https:\/\/github\.com\/jcoble\/Assembly\/releases\/download\/([^/]+)\/([^/]+)$/);
if (url.startsWith("https://api.github.com/repos/jcoble/Assembly/releases?")) {
  log({action: "list"});
  if (process.env.FAKE_FAIL_LIST) { console.error("curl: (22) fake release list unavailable"); process.exit(22); }
  console.log(JSON.stringify(releases.map(release => ({tag_name: release.tagName, draft: release.isDraft, prerelease: release.isPrerelease,
    published_at: release.publishedAt, assets: release.assets.map(name => ({name}))}))));
} else if (download) {
  const [, tag, name] = download;
  log({action: "download", tag, name});
  if (process.env.FAKE_FAIL_DOWNLOAD) { console.error("curl: (22) fake release download unavailable"); process.exit(22); }
  fs.copyFileSync(path.join(process.env.FAKE_ASSET_ROOT, tag, name), args[args.indexOf("-o") + 1]);
  if (process.env.FAKE_EDIT_DESCRIPTOR) require("node:child_process").execFileSync("python3", ["-I", "-c", `
import fcntl,json,os,sys,tempfile
p=sys.argv[1]; lock=os.open(p+'.lock',os.O_CREAT|os.O_RDWR,0o600)
try:
 fcntl.flock(lock,fcntl.LOCK_EX|fcntl.LOCK_NB)
 data=json.load(open(p)); next(a for a in data if a['id']=='codex')['cli']='/fixture/during-download'
 fd,tmp=tempfile.mkstemp(dir=os.path.dirname(p))
 with os.fdopen(fd,'w') as out: json.dump(data,out); out.flush(); os.fsync(out.fileno())
 os.replace(tmp,p)
finally: os.close(lock)
`, process.env.FAKE_EDIT_DESCRIPTOR]);
} else throw Error("unexpected curl request " + url);
JS
chmod +x "$tmp/bin/curl"
# Workbox Test has no gh and no GitHub login, so every path here must work with gh refusing to run.
printf '#!/bin/sh\necho "gh: command not found" >&2\nexit 127\n' >"$tmp/bin/gh"
chmod +x "$tmp/bin/gh"

run_agents() {
  env -u CODEX_HOME HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" FAKE_RELEASES_FILE="$tmp/releases.json" \
    FAKE_ASSET_ROOT="$tmp/releases" FAKE_CURL_CALLS="$tmp/curl-calls.jsonl" "$@" \
    bash "$here/../dotnet/scripts/agents-file.sh" "$tmp/adapters" "$tmp/agents.json"
}
expect_config() {
  local name=$1 condition=$2
  shift 2
  if ! run_agents "$@" 2>"$tmp/err"; then echo "FAIL $name: $(cat "$tmp/err")"; return 1; fi
  python3 -I - "$tmp/agents.json" "$condition" <<'PY'
import json, sys
agents = {agent["id"]: agent for agent in json.load(open(sys.argv[1]))}
claude_env = agents["claude"]["env"]
codex = json.loads(agents["codex"]["env"]["CODEX_CONFIG"])
condition = sys.argv[2]
checks = {
 "claude_connectors_off": claude_env.get("ENABLE_CLAUDEAI_MCP_SERVERS") == "false",
 "codex_plugins_default": "plugins" not in codex,
 "user_mcp_off": codex.get("mcp_servers") == {"alpha": {"enabled": False}},
 "private_user_mcp_off": codex.get("mcp_servers") == {"private_only": {"enabled": False}},
 "missing_private_user_mcp": codex.get("mcp_servers") == {},
 "claude_connectors_on": "ENABLE_CLAUDEAI_MCP_SERVERS" not in claude_env,
 "user_mcp_on": "mcp_servers" not in codex and "plugins" not in codex,
 "cli_paths": agents["claude"].get("cli", "").endswith("/claude") and "cli" not in agents["codex"],
 "claude_entrypoint": claude_env.get("CLAUDE_CODE_ENTRYPOINT") == "assembly",
 "vendor_families": agents["claude"].get("vendorFamily") == "claude" and agents["codex"].get("vendorFamily") == "codex",
 "entries": agents["claude"]["args"][0].endswith("/node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js") and agents["codex"]["args"][0].endswith("/node_modules/@agentclientprotocol/codex-acp/dist/index.js") and "air" not in agents["codex"],
}
assert checks[condition], (condition, agents)
PY
  echo "ok   $name"
}

# The app release is designated latest, but only the newest complete provider-tagged release is eligible.
mkdir -p "$tmp/private-codex"
printf '[mcp_servers.private_only]\ncommand = "private-fixture"\n' >"$tmp/private-codex/config.toml"
expect_config "explicit CODEX_HOME selects only its private MCP config" private_user_mcp_off CODEX_HOME="$tmp/private-codex"
expect_config "missing private config does not fall back to default home" missing_private_user_mcp CODEX_HOME="$tmp/absent-private-codex"
private_descriptor=$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)
if run_agents CODEX_HOME= 2>"$tmp/empty-codex-home.err"; then
  echo "FAIL explicitly empty CODEX_HOME was accepted"; exit 1
fi
grep -Fq 'CODEX_HOME must not be empty when configured' "$tmp/empty-codex-home.err"
[[ "$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)" == "$private_descriptor" ]]
echo "ok   explicitly empty CODEX_HOME refuses config lookup and preserves the descriptor"
expect_config "selects newest complete provider release, not app latest or incomplete/draft releases" entries
expect_config "records explicit adapter vendor families" vendor_families
expect_config "Claude is started with CLAUDE_CODE_ENTRYPOINT=assembly" claude_entrypoint
python3 - "$tmp/curl-calls.jsonl" <<'PY'
import json, sys
calls = [json.loads(line) for line in open(sys.argv[1])]
downloads = {call["tag"] for call in calls if call["action"] == "download"}
assert downloads == {"assembly-providers-202-1"}, downloads
PY
expect_config "by default claude.ai connectors are off" claude_connectors_off
expect_config "by default Codex plugins load" codex_plugins_default
expect_config "by default user MCP servers are off" user_mcp_off
expect_config "ASSEMBLY_CLAUDEAI_MCP=on turns connectors back on" claude_connectors_on ASSEMBLY_CLAUDEAI_MCP=on
expect_config "ASSEMBLY_USER_MCP=on loads user MCP servers" user_mcp_on ASSEMBLY_USER_MCP=on
expect_config "a CLI on PATH is named by full path" cli_paths PATH="$tmp/bin:/usr/bin:/bin"

active_bundle=$(python3 - "$tmp/agents.json" <<'PY'
import json, os, sys
agents = {a["id"]: a for a in json.load(open(sys.argv[1]))}
print(agents["claude"]["args"][0].split("/node_modules/")[0])
PY
)
[[ "$(cat "$active_bundle/provider-tag")" == assembly-providers-202-1 ]]
before_descriptor=$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)
before_tree=$(cd "$active_bundle" && find . -type f -print0 | sort -z | xargs -0 sha256sum | sha256sum | cut -d' ' -f1)

# A provider lookup failure with a valid cache succeeds and leaves the descriptor and tree byte-for-byte unchanged.
if ! run_agents FAKE_FAIL_LIST=1 2>"$tmp/offline.err"; then echo "FAIL cached offline startup: $(cat "$tmp/offline.err")"; exit 1; fi
[[ "$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)" == "$before_descriptor" ]]
[[ "$(cd "$active_bundle" && find . -type f -print0 | sort -z | xargs -0 sha256sum | sha256sum | cut -d' ' -f1)" == "$before_tree" ]]
grep -Fq 'retaining validated cached bundle assembly-providers-202-1' "$tmp/offline.err"
echo "ok   cached bundle starts offline and update failure preserves saved state"

# A successful lookup followed by an asset download failure also keeps the validated cache.
python3 - "$tmp/releases.json" <<'PY'
import json, sys
p=sys.argv[1]; releases=json.load(open(p)); releases.append({"tagName":"assembly-providers-209-1","isDraft":False,"isPrerelease":False,"publishedAt":"2026-11-03T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]}); json.dump(releases,open(p,"w"))
PY
if ! run_agents FAKE_FAIL_DOWNLOAD=1 2>"$tmp/download.err"; then echo "FAIL download fallback: $(cat "$tmp/download.err")"; exit 1; fi
[[ "$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)" == "$before_descriptor" ]]
[[ "$(cd "$active_bundle" && find . -type f -print0 | sort -z | xargs -0 sha256sum | sha256sum | cut -d' ' -f1)" == "$before_tree" ]]
grep -Fq 'retaining validated cached bundle assembly-providers-202-1' "$tmp/download.err"
echo "ok   failed provider download retains the validated cache"

# No cache plus a failed provider lookup gives a clear error and writes no descriptor or staged contents.
if env HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" FAKE_RELEASES_FILE="$tmp/releases.json" FAKE_ASSET_ROOT="$tmp/releases" FAKE_FAIL_LIST=1 \
  bash "$here/../dotnet/scripts/agents-file.sh" "$tmp/fresh-adapters" "$tmp/fresh-agents.json" 2>"$tmp/fresh.err"; then
  echo "FAIL fresh offline startup unexpectedly succeeded"; exit 1
fi
grep -Fq 'adapter update unavailable (curl: (22) fake release list unavailable), and no valid cached bundle exists' "$tmp/fresh.err"
[[ ! -e "$tmp/fresh-agents.json" ]]
[[ -z "$(find "$tmp/fresh-adapters/bundles" -mindepth 1 -maxdepth 1 -print -quit 2>/dev/null || true)" ]]
echo "ok   fresh offline startup fails clearly without writing saved state"

if env HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" FAKE_RELEASES_FILE="$tmp/releases.json" FAKE_ASSET_ROOT="$tmp/releases" FAKE_FAIL_DOWNLOAD=1 \
  bash "$here/../dotnet/scripts/agents-file.sh" "$tmp/fresh-download-adapters" "$tmp/fresh-download-agents.json" 2>"$tmp/fresh-download.err"; then
  echo "FAIL fresh download failure unexpectedly succeeded"; exit 1
fi
grep -Fq 'adapter update unavailable (curl: (22) fake release download unavailable), and no valid cached bundle exists' "$tmp/fresh-download.err"
[[ ! -e "$tmp/fresh-download-agents.json" ]]
[[ -z "$(find "$tmp/fresh-download-adapters/bundles" -mindepth 1 -maxdepth 1 -print -quit 2>/dev/null || true)" ]]
echo "ok   fresh failed download leaves no descriptor or staged bundle"

# A provider-tag crash reports its first real error, never the last line of a Node stack dump.
mkdir -p "$tmp/crash-bin"
ln -s "$tmp/bin/curl" "$tmp/crash-bin/curl"
printf '#!/bin/sh\nprintf "%%s\\n" "node:internal/child_process:1160" "" "Error: spawnSync curl ENOENT" "    at main" "  spawnargs: [" "  ]" "}" >&2\nexit 1\n' >"$tmp/crash-bin/node"
chmod +x "$tmp/crash-bin/node"
if env HOME="$tmp/home" PATH="$tmp/crash-bin:/usr/bin:/bin" FAKE_RELEASES_FILE="$tmp/releases.json" FAKE_ASSET_ROOT="$tmp/releases" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$tmp/crash-adapters" "$tmp/crash-agents.json" 2>"$tmp/crash.err"; then
  echo "FAIL provider-tag crash unexpectedly succeeded"; exit 1
fi
grep -Fq 'adapter update unavailable (Error: spawnSync curl ENOENT), and no valid cached bundle exists' "$tmp/crash.err"
echo "ok   a crashed provider lookup reports its first real error"

# A truncated archive with a matching test-manifest checksum fails staged extraction and retains the old cache.
python3 - "$tmp/releases.json" <<'PY'
import json, sys
p=sys.argv[1]; releases=json.load(open(p)); releases.append({"tagName":"assembly-providers-206-1","isDraft":False,"isPrerelease":False,"publishedAt":"2026-11-10T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]}); json.dump(releases,open(p,"w"))
PY
if ! run_agents 2>"$tmp/truncated.err"; then echo "FAIL truncated archive fallback: $(cat "$tmp/truncated.err")"; exit 1; fi
[[ "$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)" == "$before_descriptor" ]]
[[ "$(cat "$active_bundle/node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js")" == "// selected claude-agent-acp" ]]
grep -Fq 'retaining validated cached bundle assembly-providers-202-1' "$tmp/truncated.err"
[[ -z "$(find "$tmp/adapters/bundles" -maxdepth 1 -type d -name '.install.*' -print -quit)" ]]
[[ -z "$(find "$tmp/adapters/bundles" -maxdepth 1 -type d -name 'assembly-providers-206-1-*' -print -quit)" ]]
echo "ok   truncated archive leaves active bundle and descriptor intact"

# A valid new bundle plus malformed user TOML fails descriptor preparation before any publication.
python3 - "$tmp/releases.json" <<'PY'
import json, sys
p=sys.argv[1]; releases=json.load(open(p)); releases.append({"tagName":"assembly-providers-207-1","isDraft":False,"isPrerelease":False,"publishedAt":"2026-11-11T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]}); json.dump(releases,open(p,"w"))
PY
printf '[mcp_servers.alpha\n' >"$tmp/home/.codex/config.toml"
if run_agents 2>"$tmp/toml.err"; then echo "FAIL malformed TOML unexpectedly succeeded"; exit 1; fi
[[ "$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)" == "$before_descriptor" ]]
[[ "$(cat "$active_bundle/node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js")" == "// selected claude-agent-acp" ]]
grep -Fq 'TOMLDecodeError' "$tmp/toml.err"
[[ -z "$(find "$tmp/adapters/bundles" -maxdepth 1 -type d -name '.install.*' -print -quit)" ]]
[[ -z "$(find "$tmp/adapters/bundles" -maxdepth 1 -type d -name 'assembly-providers-207-1-*' -print -quit)" ]]
echo "ok   malformed TOML preserves prior bundle and descriptor byte-for-byte"

# A later complete release replaces rather than overlays the upstream tree. The old active bundle remains usable.
python3 - "$tmp/releases.json" <<'PY'
import json, sys
p=sys.argv[1]; releases=json.load(open(p)); releases.append({"tagName":"assembly-providers-208-1","isDraft":False,"isPrerelease":False,"publishedAt":"2026-11-12T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]}); json.dump(releases,open(p,"w"))
PY
printf '[mcp_servers.alpha]\ncommand = "alpha"\n' >"$tmp/home/.codex/config.toml"
run_agents
new_bundle=$(python3 - "$tmp/agents.json" <<'PY'
import json, os, sys
agents={a["id"]:a for a in json.load(open(sys.argv[1]))}; print(agents["claude"]["args"][0].split("/node_modules/")[0])
PY
)
[[ "$(cat "$new_bundle/provider-tag")" == assembly-providers-208-1 ]]
[[ ! -e "$new_bundle/obsolete-upstream-file.txt" ]]
[[ -e "$active_bundle/obsolete-upstream-file.txt" ]]
[[ "$(cat "$new_bundle/node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js")" == "// replacement claude-agent-acp" ]]
echo "ok   atomic version switch removes obsolete upstream files and retains previous bundle"

# A settings save owns the exact existing provider ID; the installer replaces only its ACP invocation/defaults.
mkdir "$tmp/owner-codex"
printf '[mcp_servers.owner_only]\ncommand = "private-fixture"\n' >"$tmp/owner-codex/config.toml"
python3 -I - "$tmp/agents.json" "$tmp/owner-codex" <<'PY'
import fcntl, json, os, sys
path, private = sys.argv[1:]
lock = os.open(path + ".lock", os.O_CREAT | os.O_RDWR, 0o600)
try:
    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    agents = json.load(open(path))
    for agent in agents:
        agent.update(cli=None if agent["id"] == "claude" else "/fixture/selected-codex", cliArgs=["--owner-option"], shadowHome="", ownerExtra={"keep": True})
        agent["env"]["OWNER_EXTRA"] = "keep"
        if agent["id"] == "claude": agent["env"]["CLAUDE_CODE_ENTRYPOINT"] = "other"
        agent["env"]["CODEX_HOME" if agent["id"] == "codex" else "CLAUDE_CONFIG_DIR"] = private if agent["id"] == "codex" else ""
    agents.append({"id": "unrelated", "name": "Owner provider", "command": "/fixture/unrelated", "args": ["unchanged"], "env": {"KEEP": "unchanged"}})
    with open(path, "w") as output: json.dump(agents, output)
finally: os.close(lock)
PY
run_agents
python3 -I - "$tmp/agents.json" "$tmp/owner-codex" <<'PY'
import json, sys
agents={a["id"]:a for a in json.load(open(sys.argv[1]))}
for name in ("claude", "codex"):
    a=agents[name]
    assert a["cli"] == (None if name == "claude" else "/fixture/selected-codex")
    assert a["cliArgs"] == ["--owner-option"] and a["shadowHome"] == "" and a["ownerExtra"] == {"keep": True}
    assert a["env"]["OWNER_EXTRA"] == "keep"
    assert a["args"][0].endswith("claude-agent-acp/dist/index.js" if name == "claude" else "codex-acp/dist/index.js")
assert agents["claude"]["env"]["CLAUDE_CONFIG_DIR"] == ""
assert agents["claude"]["env"]["CLAUDE_CODE_ENTRYPOINT"] == "assembly"
assert agents["codex"]["env"]["CODEX_HOME"] == sys.argv[2]
assert json.loads(agents["codex"]["env"]["CODEX_CONFIG"])["mcp_servers"] == {"owner_only": {"enabled": False}}
assert agents["unrelated"] == {"id": "unrelated", "name": "Owner provider", "command": "/fixture/unrelated", "args": ["unchanged"], "env": {"KEEP": "unchanged"}}
PY
echo "ok   final locked render preserves owner runtime fields and unrelated providers"

# Alias paths contend on the same permanent physical sidecar; a busy writer cannot be bypassed by a symlink.
ln -s "$tmp/agents.json" "$tmp/agents-alias.json"
ln -s "$tmp" "$tmp/directory-alias"
env -u CODEX_HOME HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" FAKE_RELEASES_FILE="$tmp/releases.json" \
  FAKE_ASSET_ROOT="$tmp/releases" FAKE_CURL_CALLS="$tmp/curl-calls.jsonl" \
  python3 -I - "$tmp/agents.json" "$tmp/directory-alias/agents-alias.json" "$here/../dotnet/scripts/agents-file.sh" "$tmp/adapters" <<'PY'
import fcntl, os, stat, subprocess, sys
path, alias, script, adapters = sys.argv[1:]
before = open(path, "rb").read()
lock = os.open(path + ".lock", os.O_CREAT | os.O_RDWR, 0o600)
try:
    inode = os.fstat(lock).st_ino
    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    busy = subprocess.run(["bash", script, adapters, alias], capture_output=True, text=True)
    assert busy.returncode != 0 and "agents file unavailable: writer busy" in busy.stderr
    assert open(path, "rb").read() == before and os.path.islink(alias)
finally: os.close(lock)
completed = subprocess.run(["bash", script, adapters, alias], capture_output=True, text=True)
assert completed.returncode == 0, completed.stderr
assert os.path.islink(alias) and os.stat(path + ".lock").st_ino == inode
assert stat.S_IMODE(os.stat(path + ".lock").st_mode) == 0o600
assert not os.path.exists(alias + ".lock")
PY
echo "ok   physical-file advisory lock refuses concurrent publication and survives atomic replacement"

# The runtime can finish a save while the unlocked download is in progress.
make_asset assembly-providers-210-1 0.99.7 2.5.6 after-owner-save no
python3 - "$tmp/releases.json" <<'PY'
import json, sys
p=sys.argv[1]; releases=json.load(open(p)); releases.append({"tagName":"assembly-providers-210-1","isDraft":False,"isPrerelease":False,"publishedAt":"2026-11-13T00:00:00Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json","assembly-adapters-linux-x64.json.sig"]}); json.dump(releases,open(p,"w"))
PY
run_agents FAKE_EDIT_DESCRIPTOR="$tmp/agents.json"
python3 -I - "$tmp/agents.json" <<'PY'
import json, sys
agents={a["id"]:a for a in json.load(open(sys.argv[1]))}
assert agents["codex"]["cli"] == "/fixture/during-download"
assert "assembly-providers-210-1" in agents["codex"]["args"][0]
assert agents["unrelated"]["env"] == {"KEEP": "unchanged"}
PY
echo "ok   final reread retains the runtime save completed during the unlocked download"

python3 -I - "$tmp/agents.json" <<'PY'
import json, sys
path=sys.argv[1]; agents=json.load(open(path)); next(a for a in agents if a["id"] == "codex")["env"].pop("CODEX_HOME")
with open(path, "w") as output: json.dump(agents, output)
PY
run_agents
python3 -I - "$tmp/agents.json" <<'PY'
import json, sys
assert "CODEX_HOME" not in next(a for a in json.load(open(sys.argv[1])) if a["id"] == "codex")["env"]
PY
echo "ok   removed home override remains absent rather than becoming an installer default"

python3 -I - "$tmp/agents.json" <<'PY'
import json, sys
path=sys.argv[1]; agents=json.load(open(path)); next(a for a in agents if a["id"] == "codex")["env"]["CODEX_HOME"]=""
with open(path, "w") as output: json.dump(agents, output)
PY
empty_owner_descriptor=$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)
if run_agents 2>"$tmp/empty-owner-home.err"; then echo "FAIL empty owner home unexpectedly succeeded"; exit 1; fi
grep -Fq 'CODEX_HOME must not be empty when configured' "$tmp/empty-owner-home.err"
[[ "$(sha256sum "$tmp/agents.json" | cut -d' ' -f1)" == "$empty_owner_descriptor" ]]
echo "ok   explicit empty owner CODEX_HOME refuses without default lookup or output replacement"

# Managed dev updates select lane-owned CLIs without copying/rebuilding an already current ACP bundle.
node --input-type=module - "$tmp/agents.json" "$tmp/current-bundle" <<'JS'
import fs from 'node:fs';
const agents=JSON.parse(fs.readFileSync(process.argv[2],'utf8'));
agents.find(a=>a.id==='codex').env.CODEX_HOME=undefined;
fs.writeFileSync(process.argv[3],agents.find(a=>a.id==='claude').args[0]);
fs.writeFileSync(process.argv[2],JSON.stringify(agents));
JS
mkdir -p "$tmp/managed-bin"
printf '#!/bin/sh\nexit 0\n' > "$tmp/managed-bin/claude"
printf '#!/bin/sh\nexit 0\n' > "$tmp/managed-bin/codex"
chmod +x "$tmp/managed-bin/claude" "$tmp/managed-bin/codex"
run_agents ASSEMBLY_MANAGED_CLIS=1 ASSEMBLY_KEEP_CURRENT_ADAPTERS=1 FAKE_FAIL_LIST=1 PATH="$tmp/managed-bin:$tmp/bin:/usr/bin:/bin"
node --input-type=module - "$tmp/agents.json" "$tmp/current-bundle" "$tmp/managed-bin" <<'JS'
import fs from 'node:fs';import assert from 'node:assert/strict';
const agents=JSON.parse(fs.readFileSync(process.argv[2],'utf8'));
assert.equal(agents.find(a=>a.id==='claude').args[0],fs.readFileSync(process.argv[3],'utf8'));
for(const id of ['claude','codex'])assert.equal(agents.find(a=>a.id===id).cli,process.argv[4]+'/'+id);
assert.ok(agents.some(a=>a.id==='unrelated'));
JS
echo 'ok   managed CLI update reuses validated ACP bundle without querying or downloading a release'

# An installed copy whose only cache is a bundle from the launcher era, upgraded while offline: that cache no longer
# validates, so the install fails and leaves the descriptor and the old bundle exactly as they were.
legacy="$tmp/legacy-adapters/bundles/assembly-providers-150-1-old"
mkdir -p "$legacy/node_modules/@agentclientprotocol/claude-agent-acp/dist" "$legacy/node_modules/@agentclientprotocol/codex-acp/dist"
echo "export const launcher = 'legacy';" >"$legacy/claude-launcher.ts"
echo '{"private":true}' >"$legacy/package.json"
echo '{"lockfileVersion":3}' >"$legacy/package-lock.json"
printf 'assembly-providers-150-1\n' >"$legacy/provider-tag"
python3 -I - "$legacy" "$tmp/legacy-agents.json" <<'PY'
import json, os, sys
bundle, out = sys.argv[1:]
versions = {"claude-agent-acp": "0.99.0", "codex-acp": "2.4.0"}
for name, version in versions.items():
    open(os.path.join(bundle, "node_modules/@agentclientprotocol", name, "package.json"), "w").write(json.dumps({"version": version}))
    open(os.path.join(bundle, "node_modules/@agentclientprotocol", name, "dist/index.js"), "w").write("// legacy " + name)
json.dump({"schemaVersion": 1, "target": "linux-x64", "versions": versions,
    "entrypoints": {"claude-agent-acp": "claude-launcher.ts", "codex-acp": "node_modules/@agentclientprotocol/codex-acp/dist/index.js"},
    "archive": {"file": "assembly-adapters-linux-x64.tar.gz", "sha256": "0" * 64},
    "smoke": {name: {"protocolVersion": 2, "info": {"version": version}, "canSteer": True} for name, version in versions.items()}},
    open(os.path.join(bundle, "provider-manifest.json"), "w"))
json.dump([{"id": "claude", "vendorFamily": "claude", "name": "Claude Code", "command": "node", "args": [os.path.join(bundle, "claude-launcher.ts")], "env": {}},
    {"id": "codex", "vendorFamily": "codex", "name": "Codex", "command": "node", "args": [os.path.join(bundle, "node_modules/@agentclientprotocol/codex-acp/dist/index.js")], "env": {}}],
    open(out, "w"))
PY
legacy_descriptor=$(sha256sum "$tmp/legacy-agents.json" | cut -d' ' -f1)
legacy_tree=$(cd "$legacy" && find . -type f -print0 | sort -z | xargs -0 sha256sum | sha256sum | cut -d' ' -f1)
if env -u CODEX_HOME HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" FAKE_RELEASES_FILE="$tmp/releases.json" FAKE_ASSET_ROOT="$tmp/releases" FAKE_FAIL_LIST=1 \
  bash "$here/../dotnet/scripts/agents-file.sh" "$tmp/legacy-adapters" "$tmp/legacy-agents.json" 2>"$tmp/legacy.err"; then
  echo "FAIL an offline upgrade over a launcher-era cache unexpectedly succeeded"; exit 1
fi
grep -Fq 'no valid cached bundle exists' "$tmp/legacy.err"
[[ "$(sha256sum "$tmp/legacy-agents.json" | cut -d' ' -f1)" == "$legacy_descriptor" ]]
[[ "$(cd "$legacy" && find . -type f -print0 | sort -z | xargs -0 sha256sum | sha256sum | cut -d' ' -f1)" == "$legacy_tree" ]]
echo "ok   an offline upgrade over a launcher-era cache fails and keeps its descriptor and bundle"

# A profile from before the stock adapters: its adapters are gone and its Codex entry still has the patched adapter's AIR field.
old="$tmp/old-profile"
mkdir -p "$old"
python3 -I - "$old/agents.json" <<'PY'
import json, sys
gone = "/gone/adapters/node_modules/@agentclientprotocol/"
json.dump([
    {"id": "claude", "name": "Claude Code", "command": "/gone/node", "args": [gone + "claude-agent-acp/dist/index.js"], "env": {}, "cli": "/owner/claude"},
    {"id": "codex", "name": "Codex", "command": "/gone/node", "args": [gone + "codex-acp/dist/index.js"], "env": {}, "air": ["sessionIndex", "asyncTasks"], "cli": "/owner/codex"},
], open(sys.argv[1], "w"))
PY
if ! env -u CODEX_HOME HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$old/adapters" "$old/agents.json" "$tmp/releases/assembly-providers-202-1" 2>"$old/err"; then
  echo "FAIL an old profile's agents file was not upgraded: $(cat "$old/err")"; exit 1
fi
python3 -I - "$old/agents.json" "$old/adapters" <<'PY'
import json, os, sys
agents = {agent["id"]: agent for agent in json.load(open(sys.argv[1]))}
bundles = os.path.realpath(sys.argv[2]) + "/bundles/"
for name in ("claude", "codex"):
    entry = agents[name]["args"][0]
    assert entry.startswith(bundles) and os.path.isfile(entry), entry
    assert os.path.isfile(agents[name]["command"]), agents[name]["command"]
    assert agents[name]["cli"] == "/owner/" + name, agents[name]
assert "air" not in agents["codex"], agents["codex"]
PY
echo "ok   an old profile whose adapters are gone and whose Codex entry has AIR is upgraded, and AIR is dropped"

# The launch's repair request over that upgraded file, now with an owner's own entry whose adapter is gone: the two
# entries the installer writes can start, so nothing is fetched and the file is left exactly as it is.
python3 -I - "$old/agents.json" <<'PY'
import json, sys
path = sys.argv[1]; agents = json.load(open(path))
agents.append({"id": "second", "name": "Second", "command": agents[0]["command"], "args": ["/gone/node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js"], "env": {}})
json.dump(agents, open(path, "w"))
PY
repair_descriptor=$(sha256sum "$old/agents.json" | cut -d' ' -f1)
if ! env -u CODEX_HOME HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" FAKE_RELEASES_FILE="$tmp/releases.json" FAKE_ASSET_ROOT="$tmp/releases" \
  FAKE_CURL_CALLS="$old/curl-calls.jsonl" ASSEMBLY_REPAIR_ONLY=1 bash "$here/../dotnet/scripts/agents-file.sh" "$old/adapters" "$old/agents.json" 2>"$old/err"; then
  echo "FAIL a repair with nothing of the installer's to repair did not succeed: $(cat "$old/err")"; exit 1
fi
[[ ! -e "$old/curl-calls.jsonl" ]] || { echo "FAIL a repair with nothing to repair read the network: $(cat "$old/curl-calls.jsonl")"; exit 1; }
[[ "$(sha256sum "$old/agents.json" | cut -d' ' -f1)" == "$repair_descriptor" ]]
echo "ok   a repair request fetches nothing and changes nothing when only an owner's own entry is missing its adapter"

# When the Antigravity CLI (`agy`) is installed, agents-file.sh registers it alongside Claude Code and Codex.
agy_profile="$tmp/agy-profile"
mkdir -p "$agy_profile" "$tmp/agy-home/.local/bin"
printf '#!/bin/sh\nexit 0\n' >"$tmp/agy-home/.local/bin/agy"
chmod +x "$tmp/agy-home/.local/bin/agy"
if ! env -u CODEX_HOME HOME="$tmp/agy-home" PATH="$tmp/bin:/usr/bin:/bin" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$agy_profile/adapters" "$agy_profile/agents.json" "$tmp/releases/assembly-providers-202-1" 2>"$agy_profile/err"; then
  echo "FAIL agy registration failed: $(cat "$agy_profile/err")"; exit 1
fi
python3 -I - "$agy_profile/agents.json" "$tmp/agy-home/.local/bin/agy" <<'PY'
import json, sys
agents = json.load(open(sys.argv[1]))
by_id = {agent["id"]: agent for agent in agents}
agy = by_id["antigravity"]
assert agents[0]["id"] == "antigravity", agents
assert agy["vendorFamily"] == "antigravity", agy
assert agy["name"] == "Antigravity", agy
assert agy["command"] == sys.argv[2], agy
assert agy["args"] == ["acp"], agy
assert agy["cli"] == sys.argv[2], agy
assert "claude" in by_id and "codex" in by_id, by_id
PY
echo "ok   installed agy CLI is registered first as Antigravity alongside Claude Code and Codex"

# Reproduces the live assembly-providers-42248296582-1 failure: an unsigned legacy ACP v1 manifest
# (protocolVersion 1, agentInfo instead of info, no canSteer) must be rejected before downloading the 330 MB archive,
# with diagnostic details naming the mismatched protocolVersion.
v1_dir="$tmp/releases/assembly-providers-42248296582-1"
mkdir -p "$v1_dir"
printf 'fake-v1-archive' >"$v1_dir/assembly-adapters-linux-x64.tar.gz"
python3 -I - "$v1_dir/assembly-adapters-linux-x64.json" <<'PY'
import json, sys
json.dump({
    "schemaVersion": 1, "target": "linux-x64",
    "versions": {"claude-agent-acp": "0.101.0", "codex-acp": "2.5.0"},
    "entrypoints": {
        "claude-agent-acp": "node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js",
        "codex-acp": "node_modules/@agentclientprotocol/codex-acp/dist/index.js",
    },
    "archive": {"file": "assembly-adapters-linux-x64.tar.gz", "sha256": "0" * 64},
    "smoke": {
        "claude-agent-acp": {"protocolVersion": 1, "agentInfo": {"name": "@agentclientprotocol/claude-agent-acp", "version": "0.101.0"}},
        "codex-acp": {"protocolVersion": 1, "agentInfo": {"name": "@agentclientprotocol/codex-acp", "version": "2.5.0"}},
    },
}, open(sys.argv[1], "w"))
PY
v1_calls="$tmp/v1-curl-calls.jsonl"
if env -u CODEX_HOME HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" \
  FAKE_RELEASES_FILE="$tmp/releases.json" FAKE_ASSET_ROOT="$tmp/releases" FAKE_CURL_CALLS="$v1_calls" \
  ASSEMBLY_ADAPTER_TAG=assembly-providers-42248296582-1 \
  bash "$here/../dotnet/scripts/agents-file.sh" "$tmp/v1-adapters" "$tmp/v1-agents.json" 2>"$tmp/v1.err"; then
  echo "FAIL legacy ACP v1 manifest unexpectedly succeeded"; exit 1
fi
grep -Fq 'provider manifest has invalid smoke proof: claude-agent-acp' "$tmp/v1.err"
grep -Fq 'protocolVersion=1' "$tmp/v1.err"
python3 -I - "$v1_calls" <<'PY'
import json, sys
calls = [json.loads(line) for line in open(sys.argv[1])]
downloaded = [c["name"] for c in calls if c["action"] == "download"]
assert downloaded == ["assembly-adapters-linux-x64.json"], downloaded
PY
echo "ok   legacy ACP v1 manifest fails with protocolVersion detail before downloading the archive"

# When only an unsigned legacy release exists, provider-tag refuses it before downloading any manifest or archive.
cat >"$tmp/unsigned-only.json" <<'JSON'
[
 {"tagName":"assembly-providers-42248296582-1","isLatest":false,"isDraft":false,"isPrerelease":false,"publishedAt":"2026-11-06T16:07:21Z","assets":["assembly-adapters-linux-x64.tar.gz","assembly-adapters-linux-x64.json"]}
]
JSON
unsigned_calls="$tmp/unsigned-curl-calls.jsonl"
if env -u CODEX_HOME HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" \
  FAKE_RELEASES_FILE="$tmp/unsigned-only.json" FAKE_ASSET_ROOT="$tmp/releases" FAKE_CURL_CALLS="$unsigned_calls" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$tmp/unsigned-adapters" "$tmp/unsigned-agents.json" 2>"$tmp/unsigned.err"; then
  echo "FAIL unsigned legacy release unexpectedly succeeded"; exit 1
fi
grep -Fq 'No eligible published provider release' "$tmp/unsigned.err"
python3 -I - "$unsigned_calls" <<'PY'
import json, sys
calls = [json.loads(line) for line in open(sys.argv[1])]
assert [c for c in calls if c["action"] == "download"] == [], calls
PY
echo "ok   unsigned legacy release is skipped without downloading manifest or archive"

# Regression test for stock macOS /usr/bin/python3 (Python 3.9): runs without stdlib tomllib,
# hashlib.file_digest, or GNU sha256sum in PATH, and still parses [mcp_servers.<name>] and rejects malformed TOML.
py39_bin="$tmp/py39-bin"
py39_profile="$tmp/py39-profile"
py39_home="$tmp/py39-home"
mkdir -p "$py39_bin" "$py39_profile" "$py39_home/.codex"
ln -s "$(command -v node)" "$py39_bin/node"
ln -s "$tmp/bin/curl" "$py39_bin/curl"
real_python3=$(command -v python3)
cat >"$py39_bin/python3" <<PYWRAP
#!/usr/bin/env bash
if [[ "\${1:-}" == "-I" && "\${2:-}" == "-" ]]; then
  shift 2
  exec "$real_python3" -I -c 'import hashlib, sys; sys.modules["tomllib"] = None; hasattr(hashlib, "file_digest") and delattr(hashlib, "file_digest"); code = sys.stdin.read(); sys.argv = ["-"] + sys.argv[1:]; exec(compile(code, "<stdin>", "exec"), {"__name__": "__main__"})' "\$@"
fi
exec "$real_python3" "\$@"
PYWRAP
chmod +x "$py39_bin/python3"
printf '[mcp_servers.alpha]\ncommand = "a"\n\n[mcp_servers."quoted-one"]\ncommand = "q"\n\n[mcp_servers.alpha.env]\nFOO = "bar"\n' >"$py39_home/.codex/config.toml"
manifest_sha=$(sha256sum "$tmp/releases/assembly-providers-202-1/assembly-adapters-linux-x64.json" | cut -d' ' -f1)
if ! env -u CODEX_HOME HOME="$py39_home" PATH="$py39_bin:/usr/bin:/bin" \
  ASSEMBLY_ADAPTER_MANIFEST_SHA256="$manifest_sha" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$py39_profile/adapters" "$py39_profile/agents.json" "$tmp/releases/assembly-providers-202-1" 2>"$py39_profile/err"; then
  echo "FAIL Python 3.9 compatibility run failed: $(cat "$py39_profile/err")"; exit 1
fi
python3 -I - "$py39_profile/agents.json" <<'PY'
import json, sys
agents = {a["id"]: a for a in json.load(open(sys.argv[1]))}
codex = json.loads(agents["codex"]["env"]["CODEX_CONFIG"])
assert codex["mcp_servers"] == {"alpha": {"enabled": False}, "quoted-one": {"enabled": False}}, codex
PY
printf '[mcp_servers.broken\n' >"$py39_home/.codex/config.toml"
if env -u CODEX_HOME HOME="$py39_home" PATH="$py39_bin:/usr/bin:/bin" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$py39_profile/adapters" "$py39_profile/agents.json" "$tmp/releases/assembly-providers-202-1" 2>"$py39_profile/bad.err"; then
  echo "FAIL Python 3.9 fallback accepted malformed TOML"; exit 1
fi
grep -Fq 'TOMLDecodeError' "$py39_profile/bad.err"
echo "ok   Python 3.9 fallback works without tomllib/file_digest and rejects malformed TOML"

# When the Muse CLI (`muse`) is installed in ~/.local/bin, agents-file.sh registers it alongside Claude Code and Codex.
muse_profile="$tmp/muse-profile"
mkdir -p "$muse_profile" "$tmp/muse-home/.local/bin"
printf '#!/bin/sh\nexit 0\n' >"$tmp/muse-home/.local/bin/muse"
chmod +x "$tmp/muse-home/.local/bin/muse"
if ! env -u CODEX_HOME HOME="$tmp/muse-home" PATH="$tmp/bin:/usr/bin:/bin" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$muse_profile/adapters" "$muse_profile/agents.json" "$tmp/releases/assembly-providers-202-1" 2>"$muse_profile/err"; then
  echo "FAIL muse registration failed: $(cat "$muse_profile/err")"; exit 1
fi
python3 -I - "$muse_profile/agents.json" "$tmp/muse-home/.local/bin/muse" <<'PY'
import json, sys
agents = json.load(open(sys.argv[1]))
by_id = {agent["id"]: agent for agent in agents}
muse = by_id["muse"]
assert muse["vendorFamily"] == "muse", muse
assert muse["name"] == "Muse", muse
assert muse["command"] == sys.argv[2], muse
assert muse["args"] == ["acp"], muse
assert muse["cli"] == sys.argv[2], muse
assert muse["env"] == {}, muse
assert "claude" in by_id and "codex" in by_id, by_id
PY
echo "ok   installed muse CLI is registered as Muse alongside Claude Code and Codex"

# When muse is NOT installed, agents-file.sh omits muse cleanly even under ASSEMBLY_MANAGED_CLIS=1.
no_muse_profile="$tmp/no-muse-profile"
mkdir -p "$no_muse_profile" "$tmp/no-muse-home" "$tmp/no-muse-bin"
ln -s "$(command -v node)" "$tmp/no-muse-bin/node"
printf '#!/bin/sh\nexit 0\n' >"$tmp/no-muse-bin/claude"
printf '#!/bin/sh\nexit 0\n' >"$tmp/no-muse-bin/codex"
chmod +x "$tmp/no-muse-bin/claude" "$tmp/no-muse-bin/codex"
if ! env -u CODEX_HOME HOME="$tmp/no-muse-home" PATH="$tmp/no-muse-bin:/usr/bin:/bin" ASSEMBLY_MANAGED_CLIS=1 \
  bash "$here/../dotnet/scripts/agents-file.sh" "$no_muse_profile/adapters" "$no_muse_profile/agents.json" "$tmp/releases/assembly-providers-202-1" 2>"$no_muse_profile/err"; then
  echo "FAIL managed CLI update without muse failed: $(cat "$no_muse_profile/err")"; exit 1
fi
python3 -I - "$no_muse_profile/agents.json" <<'PY'
import json, sys
by_id = {agent["id"]: agent for agent in json.load(open(sys.argv[1]))}
assert "muse" not in by_id, by_id
assert "claude" in by_id and "codex" in by_id, by_id
PY
echo "ok   absent muse CLI is cleanly omitted including under ASSEMBLY_MANAGED_CLIS=1"

# Bug 4C-1: Fast-path (zero Node-hosted adapters needed) preserves existing env & owner fields on antigravity & muse.
fast_profile="$tmp/fast-env-profile"
fast_home="$tmp/fast-env-home"
fast_bin="$tmp/fast-env-bin"
mkdir -p "$fast_profile" "$fast_home" "$fast_bin"
printf '#!/bin/sh\nexit 0\n' >"$fast_bin/agy"
printf '#!/bin/sh\nexit 0\n' >"$fast_bin/muse"
chmod +x "$fast_bin/agy" "$fast_bin/muse"
python3 -I - "$fast_profile/agents.json" "$fast_bin" <<'PY'
import json, sys
path, bin_dir = sys.argv[1:]
json.dump([
    {
        "id": "antigravity",
        "vendorFamily": "antigravity",
        "name": "Antigravity",
        "command": bin_dir + "/agy",
        "args": ["acp"],
        "cli": bin_dir + "/agy",
        "env": {"CUSTOM_AGY_FLAG": "keep-agy", "PATH": "/custom/agy"},
        "ownerExtra": {"keep": 1},
    },
    {
        "id": "muse",
        "vendorFamily": "muse",
        "name": "Muse",
        "command": bin_dir + "/muse",
        "args": ["acp"],
        "cli": bin_dir + "/muse",
        "env": {"CUSTOM_MUSE_FLAG": "keep-muse", "XDG_CONFIG_HOME": "/custom/xdg"},
    },
    {
        "id": "custom-ext",
        "name": "Custom",
        "command": "/bin/sh",
        "args": [],
        "env": {"KEEP": "yes"},
    },
], open(path, "w"))
PY
if ! env -u CODEX_HOME HOME="$fast_home" PATH="$fast_bin:/usr/bin:/bin" \
  FAKE_FAIL_LIST=1 ASSEMBLY_WANT_PROVIDERS="antigravity,muse" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$fast_profile/adapters" "$fast_profile/agents.json" 2>"$fast_profile/err"; then
  echo "FAIL fast-path builtin_cli env preservation failed: $(cat "$fast_profile/err")"; exit 1
fi
python3 -I - "$fast_profile/agents.json" "$fast_bin" <<'PY'
import json, sys
by_id = {agent["id"]: agent for agent in json.load(open(sys.argv[1]))}
bin_dir = sys.argv[2]
assert by_id["antigravity"]["env"] == {"CUSTOM_AGY_FLAG": "keep-agy", "PATH": "/custom/agy"}, by_id["antigravity"]
assert by_id["antigravity"]["ownerExtra"] == {"keep": 1}, by_id["antigravity"]
assert by_id["antigravity"]["command"] == bin_dir + "/agy" and by_id["antigravity"]["cli"] == bin_dir + "/agy", by_id["antigravity"]
assert by_id["muse"]["env"] == {"CUSTOM_MUSE_FLAG": "keep-muse", "XDG_CONFIG_HOME": "/custom/xdg"}, by_id["muse"]
assert by_id["muse"]["command"] == bin_dir + "/muse" and by_id["muse"]["cli"] == bin_dir + "/muse", by_id["muse"]
assert by_id["custom-ext"]["env"] == {"KEEP": "yes"}, by_id["custom-ext"]
PY
echo "ok   fast-path preserves existing env and custom fields for antigravity and muse"

# Bug 4C-2: ASSEMBLY_REPAIR_ONLY succeeds without KeyError on partial providers (claude-only without codex, or builtin_cli-only).
partial_profile="$tmp/partial-repair-profile"
mkdir -p "$partial_profile"
claude_partial_entry=$(python3 -I - "$old/agents.json" <<'PY'
import json, sys
agents = {a["id"]: a for a in json.load(open(sys.argv[1]))}
print(agents["claude"]["args"][0])
PY
)
python3 -I - "$partial_profile/agents.json" "$tmp/bin/node" "$claude_partial_entry" <<'PY'
import json, sys
out_path, node_bin, claude_entry = sys.argv[1:]
json.dump([
    {"id": "claude", "vendorFamily": "claude", "name": "Claude Code", "command": node_bin, "args": [claude_entry], "env": {}},
    {"id": "broken-custom", "name": "Custom", "command": node_bin, "args": ["/gone/custom/index.js"], "env": {}},
], open(out_path, "w"))
PY
partial_before=$(sha256sum "$partial_profile/agents.json" | cut -d' ' -f1)
if ! env -u CODEX_HOME HOME="$tmp/home" PATH="$tmp/bin:/usr/bin:/bin" \
  FAKE_RELEASES_FILE="$tmp/releases.json" FAKE_ASSET_ROOT="$tmp/releases" \
  FAKE_CURL_CALLS="$partial_profile/curl.jsonl" ASSEMBLY_REPAIR_ONLY=1 \
  bash "$here/../dotnet/scripts/agents-file.sh" "$old/adapters" "$partial_profile/agents.json" 2>"$partial_profile/err"; then
  echo "FAIL ASSEMBLY_REPAIR_ONLY failed on claude-only partial agents.json: $(cat "$partial_profile/err")"; exit 1
fi
[[ ! -e "$partial_profile/curl.jsonl" ]] || { echo "FAIL partial repair touched network"; exit 1; }
[[ "$(sha256sum "$partial_profile/agents.json" | cut -d' ' -f1)" == "$partial_before" ]]
if ! env -u CODEX_HOME HOME="$tmp/home" PATH="$fast_bin:$tmp/bin:/usr/bin:/bin" \
  FAKE_FAIL_LIST=1 ASSEMBLY_REPAIR_ONLY=1 ASSEMBLY_WANT_PROVIDERS="antigravity,muse" \
  bash "$here/../dotnet/scripts/agents-file.sh" "$fast_profile/adapters" "$fast_profile/agents.json" 2>"$fast_profile/repair.err"; then
  echo "FAIL ASSEMBLY_REPAIR_ONLY failed on builtin_cli-only agents.json: $(cat "$fast_profile/repair.err")"; exit 1
fi
echo "ok   ASSEMBLY_REPAIR_ONLY handles partial provider configs without KeyError or network calls"
