import { spawn, execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { appendFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { createInterface } from "node:readline";
import { fileURLToPath, pathToFileURL } from "node:url";

const names = ["claude-agent-acp", "codex-acp"] as const;
type Versions = Record<(typeof names)[number], string>;
const targets = ["darwin-arm64", "darwin-x64", "linux-x64"];
const providerRepo = "jcoble/Assembly";
const entrypoint = (name: string) => "node_modules/@agentclientprotocol/" + name + "/dist/index.js";

function saveManifest(path: string, manifest: unknown) {
  const temporary = `${path}.${process.pid}.tmp`;
  try {
    writeFileSync(temporary, JSON.stringify(manifest, null, 2) + "\n");
    renameSync(temporary, path);
  } finally { rmSync(temporary, { force: true }); }
}

export function validateVersions(value: unknown): Versions {
  if (!value || typeof value !== "object") throw new Error("Expected versions of both supported adapters");
  const data = value as Record<string, unknown>;
  if (Object.keys(data).some(key => !names.includes(key as typeof names[number]))) throw new Error("Only supported adapters are allowed");
  for (const name of names) {
    if (typeof data[name] !== "string" || !/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(data[name])) {
      throw new Error(name + " must have an exact stable version");
    }
  }
  return data as Versions;
}

// A public read, not gh: Workbox Test has neither gh nor a GitHub login. One list call carries every release's assets.
// The token only raises the rate limit (CI's shared addresses); it goes on stdin so no process listing shows it.
export function latestProviderTag(target: string): string | undefined {
  if (!targets.includes(target)) throw new Error("Unsupported target: " + target);
  const auth = process.env.GH_TOKEN ? 'header = "Authorization: Bearer ' + process.env.GH_TOKEN + '"\n' : "";
  const releases = JSON.parse(execFileSync("curl", ["-fsSL", "--connect-timeout", "10", "--max-time", "60", "--config", "-",
    "-H", "Accept: application/vnd.github+json", "https://api.github.com/repos/" + providerRepo + "/releases?per_page=100"],
    { encoding: "utf8", input: auth, stdio: ["pipe", "pipe", "inherit"] }));
  const candidates = releases.filter((release: any) =>
    typeof release.tag_name === "string" && /^assembly-providers-\d+-\d+$/.test(release.tag_name) &&
    release.draft !== true && release.prerelease !== true)
    .sort((a: any, b: any) => Date.parse(b.published_at) - Date.parse(a.published_at));
  // Match RemoteReleaseFeed and publishBundles: only signed ACP v2 releases with .json.sig qualify.
  const required = [
    "assembly-adapters-" + target + ".tar.gz",
    "assembly-adapters-" + target + ".json",
    "assembly-adapters-" + target + ".json.sig",
  ];
  for (const release of candidates) {
    const assets = new Set((release.assets ?? []).map((asset: any) => asset.name));
    if (required.every(name => assets.has(name))) return release.tag_name;
  }
  return undefined;
}

export function validateProviderAsset(manifestPath: string, archivePath: string, target: string) {
  const manifest = JSON.parse(readFileSync(manifestPath, "utf8"));
  const file = "assembly-adapters-" + target + ".tar.gz";
  if (manifest.schemaVersion !== 1 || manifest.target !== target || manifest.archive?.file !== file ||
    manifest.entrypoints?.["claude-agent-acp"] !== entrypoint("claude-agent-acp") ||
    manifest.entrypoints?.["codex-acp"] !== entrypoint("codex-acp")) throw new Error("Mismatched provider manifest: " + target);
  const versions = validateVersions(manifest.versions);
  const checksum = createHash("sha256").update(readFileSync(archivePath)).digest("hex");
  if (manifest.archive.sha256 !== checksum) throw new Error("Corrupted provider archive: " + target);
  if (names.some(name => manifest.smoke?.[name]?.protocolVersion !== 2 ||
    manifest.smoke?.[name]?.info?.version !== versions[name] || manifest.smoke?.[name]?.canSteer !== true)) {
    throw new Error("Mismatched provider smoke proof: " + target);
  }
  return manifest;
}

// An adapter steers either through _session/steering (probed: an unknown session must be session-not-found) or by
// taking a session/prompt while its turn runs (legacy capabilities._meta.claudeCode.promptQueueing, or stock ACP v2
// @agentclientprotocol/claude-agent-acp 0.110+ where mid-turn prompt queueing is built in permanently).
export function smokeAdapter(entry: string, home: string): Promise<Record<string, any>> {
  return new Promise((resolveSmoke, rejectSmoke) => {
    for (const dir of [home, join(home, "codex"), join(home, "claude")]) mkdirSync(dir, { recursive: true });
    const child = spawn(process.execPath, [entry], {
      cwd: home, detached: true, stdio: ["pipe", "pipe", "pipe"],
      env: {
        PATH: process.env.PATH, HOME: home, TMPDIR: home,
        CODEX_HOME: join(home, "codex"), CLAUDE_CONFIG_DIR: join(home, "claude"),
      },
    });
    let result: Record<string, any> | undefined, failure: Error | undefined, stderr = "";
    const lines = createInterface({ input: child.stdout });
    // Only this saved process group, created for the probe, is ever stopped.
    const stop = () => {
      if (child.pid) {
        try { process.kill(-child.pid, "SIGKILL"); } catch (error) {
          if ((error as NodeJS.ErrnoException).code !== "ESRCH") failure = error as Error;
        }
      }
    };
    const deadline = setTimeout(() => { failure = new Error("ACP initialize timed out"); stop(); }, 20_000);
    child.stderr.on("data", chunk => { stderr = (stderr + chunk).slice(-4000); });
    child.stdin.on("error", () => {}); // Early exit is reported by close with its stderr.
    child.on("error", error => { failure = error; });
    lines.on("line", line => {
      try {
        const message = JSON.parse(line);
        if (message.id === 1) {
          if (message.error || message.result?.protocolVersion !== 2) throw new Error("Invalid ACP initialize response: " + line);
          result = message.result;
          if (result._meta?.steering?.supported === true) {
            child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: 2, method: "_session/steering", params: {
              sessionId: "assembly-package-smoke-missing-session", prompt: [{ type: "text", text: "smoke" }],
              _meta: { steering: { idleBehavior: "promptRequired" } },
            } }) + "\n");
          } else if (
            result.capabilities?._meta?.claudeCode?.promptQueueing === true ||
            (result.info?.name === "@agentclientprotocol/claude-agent-acp" &&
              result.capabilities?._meta?.claudeCode?.promptQueueing !== false)
          ) stop();
          else throw new Error("Adapter does not advertise ACP v2 steering: " + line);
        } else if (message.id === 2) {
          if (message.error?.code !== -32002 || message.error.code === -32601) throw new Error("Invalid ACP v2 steering route response: " + line);
          result.steeringSessionNotFound = true;
          stop();
        } else return;
      } catch (error) { failure = error as Error; stop(); }
    });
    child.on("close", code => {
      clearTimeout(deadline); lines.close();
      if (failure) rejectSmoke(failure);
      else if (!result) rejectSmoke(new Error("ACP exited before initialize (" + code + "): " + stderr));
      else if (result._meta?.steering?.supported === true && result.steeringSessionNotFound !== true) rejectSmoke(new Error("ACP v2 steering route did not return session-not-found: " + stderr));
      else resolveSmoke(result);
    });
    child.stdin.write(JSON.stringify({
      jsonrpc: "2.0", id: 1, method: "initialize",
      params: { protocolVersion: 2, capabilities: {}, info: { name: "assembly-package-check", version: "1" } },
    }) + "\n");
  });
}

// macOS can drop a .DS_Store into a folder mid-removal (ENOTEMPTY); retry so cleanup never fails a finished build.
const removeTemporary = { recursive: true, force: true, maxRetries: 5, retryDelay: 100 };

export function archiveBundle(bundle: string, output: string, target: string, versions: Versions, replace = false) {
  validateVersions(versions);
  if (!targets.includes(target)) throw new Error("Unsupported target: " + target);
  for (const name of names) {
    const actual = JSON.parse(readFileSync(join(bundle, "node_modules/@agentclientprotocol", name, "package.json"), "utf8")).version;
    if (actual !== versions[name]) throw new Error(name + " version mismatch: " + actual);
    readFileSync(join(bundle, entrypoint(name)));
  }
  const file = "assembly-adapters-" + target + ".tar.gz";
  const archive = join(output, file);
  if (!replace && existsSync(archive)) throw new Error("Refusing to overwrite " + archive);
  const staging = mkdtempSync(join(output, ".archive-"));
  try {
    const temporary = join(staging, file);
    execFileSync("tar", ["-czf", temporary, "-C", bundle, "package.json", "package-lock.json", "node_modules"]);
    renameSync(temporary, archive);
  } finally { rmSync(staging, removeTemporary); }
  const manifest = {
    schemaVersion: 1, target, nodeMajor: Number(process.versions.node.split(".")[0]), versions,
    entrypoints: { "claude-agent-acp": entrypoint("claude-agent-acp"), "codex-acp": entrypoint("codex-acp") },
    archive: { file, sha256: createHash("sha256").update(readFileSync(archive)).digest("hex") },
  };
  saveManifest(join(output, "assembly-adapters-" + target + ".json"), manifest);
  return manifest;
}


function publishBundles(assetPath: string, versions: Versions, tag: string, commit: string) {
  if (!tag || !commit) throw new Error("Publish requires a tag and commit");
  const directory = resolve(assetPath);
  const expected = targets.flatMap(target => [".tar.gz", ".json", ".json.sig"].map(extension => "assembly-adapters-" + target + extension)).sort();
  if (JSON.stringify(readdirSync(directory).sort()) !== JSON.stringify(expected)) throw new Error("Incomplete or unexpected release assets");
  for (const target of targets) {
    const file = "assembly-adapters-" + target + ".tar.gz";
    const manifest = JSON.parse(readFileSync(join(directory, "assembly-adapters-" + target + ".json"), "utf8"));
    if (manifest.schemaVersion !== 1 || manifest.target !== target || manifest.archive?.file !== file) throw new Error("Mismatched target manifest: " + target);
    const recorded = validateVersions(manifest.versions);
    if (names.some(name => recorded[name] !== versions[name])) throw new Error("Mismatched release versions: " + target);
    const hash = createHash("sha256").update(readFileSync(join(directory, file))).digest("hex");
    if (manifest.archive.sha256 !== hash) throw new Error("Corrupted release archive: " + target);
    if (names.some(name => manifest.smoke?.[name]?.protocolVersion !== 2 || manifest.smoke?.[name]?.info?.version !== versions[name] || manifest.smoke?.[name]?.canSteer !== true)) {
      throw new Error("Mismatched initialization proof: " + target);
    }
  }
  const gh = (args: string[]) => execFileSync("gh", ["release", ...args], { stdio: "inherit" });
  gh(["create", tag, "--target", commit, "--draft", "--title", "Provider adapters " + tag,
    "--notes", "Exact upstream versions: " + JSON.stringify(versions) + ". Archives contain production lockfiles; signed manifests contain SHA-256 and ACP initialization responses.", "--latest=false"]);
  gh(["upload", tag, ...expected.map(file => join(directory, file))]);
  gh(["edit", tag, "--draft=false", "--latest=false"]);
}

// What this checkout packages from, recorded in each manifest so a later run can tell whether it would build the same.
// Loaded here because a release ships this script alone, and installing never needs it.
export async function packagingDigest(root = fileURLToPath(new URL("../", import.meta.url))) {
  const { adapterSources, sourcesDigest } = await import("./dev-remote-identity.ts");
  return sourcesDigest(adapterSources, async file => existsSync(join(root, file)) ? readFileSync(join(root, file)) : undefined);
}

// True unless every target's latest release already has these upstream versions and these packaging inputs.
export function releaseBehind(versions: Versions, packaging: string, log = console.log) {
  for (const target of targets) {
    const tag = latestProviderTag(target);
    if (!tag) { log("no published release for " + target); return true; }
    const manifest = JSON.parse(execFileSync("curl", ["-fsSL", "--connect-timeout", "10", "--max-time", "60",
      "https://github.com/" + providerRepo + "/releases/download/" + tag + "/assembly-adapters-" + target + ".json"], { encoding: "utf8" }));
    const changed = names.filter(name => manifest.versions?.[name] !== versions[name]);
    if (changed.length) { log(target + " in " + tag + " is behind upstream: " + changed.join(", ")); return true; }
    if (manifest.packaging !== packaging) { log(target + " in " + tag + " was packaged from different inputs"); return true; }
  }
  log("the latest release already has these versions and packaging inputs");
  return false;
}

async function main() {
  const [command, ...args] = process.argv.slice(2);
  if (command === "resolve") {
    const versions = Object.fromEntries(names.map(name => [name, JSON.parse(execFileSync(
      "npm", ["view", "@agentclientprotocol/" + name + "@latest", "version", "--json", "--registry=https://registry.npmjs.org"],
      { encoding: "utf8" },
    ))]));
    const result = JSON.stringify(validateVersions(versions));
    if (process.env.GITHUB_OUTPUT) appendFileSync(process.env.GITHUB_OUTPUT, "versions=" + result + "\n");
    console.log(result);
    return;
  }
  if (command === "behind") {
    const build = releaseBehind(validateVersions(JSON.parse(args[0])), await packagingDigest());
    if (process.env.GITHUB_OUTPUT) appendFileSync(process.env.GITHUB_OUTPUT, "build=" + build + "\n");
    console.log("build=" + build);
    return;
  }
  if (command === "provider-tag") {
    // agents-file.sh reports stderr's first error, so a failed lookup prints no Node stack dump.
    try {
      const tag = latestProviderTag(args[0]);
      if (!tag) throw new Error("No eligible published provider release contains the required platform assets");
      console.log(tag);
    } catch (error) {
      console.error(error instanceof Error ? error.message : String(error));
      process.exitCode = 1;
    }
    return;
  }
  if (command === "publish") {
    const [assetPath, versionsJson, tag, commit] = args;
    publishBundles(assetPath, validateVersions(JSON.parse(versionsJson)), tag, commit);
    return;
  }
  const [target, versionsJson, outputPath] = args;
  if (!["build", "build-local"].includes(command) || !outputPath) throw new Error("Usage: package-adapters.ts resolve | behind <versions-json> | provider-tag <target> | build <target> <versions-json> <output>");
  if (!targets.includes(target) || target !== process.platform + "-" + process.arch) throw new Error("Build requires a native runner for " + target);
  const versions = validateVersions(JSON.parse(versionsJson));
  const output = resolve(outputPath);
  mkdirSync(output, { recursive: true });
  const scratch = mkdtempSync(join(output, ".package-"));
  try {
    const bundle = join(scratch, "bundle"), unpacked = join(scratch, "unpacked"), home = join(scratch, "npm-home");
    mkdirSync(bundle); mkdirSync(unpacked); mkdirSync(home);
    writeFileSync(join(bundle, "package.json"), JSON.stringify({
      private: true,
      dependencies: Object.fromEntries(names.map(name => ["@agentclientprotocol/" + name, versions[name]])),
    }, null, 2) + "\n");
    execFileSync("npm", ["install", "--omit=dev", "--ignore-scripts", "--no-audit", "--no-fund", "--registry=https://registry.npmjs.org"], {
      cwd: bundle, stdio: ["ignore", "inherit", "inherit"],
      env: { PATH: process.env.PATH, HOME: home, npm_config_cache: join(scratch, "cache"), npm_config_engine_strict: "true" },
    });
    const manifest = archiveBundle(bundle, output, target, versions, command === "build-local");
    execFileSync("tar", ["-xzf", join(output, manifest.archive.file), "-C", unpacked]);
    const smoke: Record<string, any> = {};
    for (const name of names) smoke[name] = await smokeAdapter(join(unpacked, manifest.entrypoints[name]), join(scratch, "probe-" + name));
    // smokeAdapter resolves only for an adapter that can steer by one of the two routes.
    for (const name of names) smoke[name] = { ...smoke[name], canSteer: true };
    const verified = { ...manifest, smoke, packaging: await packagingDigest() };
    saveManifest(join(output, "assembly-adapters-" + target + ".json"), verified);
    console.log(JSON.stringify(verified, null, 2));
  } finally {
    rmSync(scratch, removeTemporary);
  }
}
if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  main().catch(error => { console.error(error); process.exitCode = 1; });
}
