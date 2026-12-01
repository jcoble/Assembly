// Lightweight, read-only startup summary probe & formatter for `scripts/bench.sh up`.
// Never spawns ACP adapters and never fails startup when a CLI is missing or signed out.
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';

const exec = promisify(execFile);

export type AuthState = 'SIGNED IN' | 'NOT SIGNED IN' | 'MISSING';

export type CliStatus = {
  cli: string;
  version: string | null;
  auth: AuthState;
  detail?: string;
};

export type HostStatus = {
  clis: CliStatus[];
  agentIds: string[];
  agentsFileStatus: 'ok' | 'missing' | 'invalid';
};

export type BannerInput = {
  mode: 'ready' | 'fresh';
  release: boolean;
  profile: string;
  api: string;
  display: string;
  remoteHost: string;
  remotePort: number;
  remoteUnit: string;
  local: HostStatus;
  remote: HostStatus;
};

type CliProbeSpec = {
  bin: string;
  authKind: 'json-logged-in' | 'exit-and-text' | 'nonempty-file';
  authArgs?: string[];
  tokenFileExpr?: string;
  journeyKey?: string;
};

export const CLI_PROBES: readonly CliProbeSpec[] = [
  { bin: 'claude', authKind: 'json-logged-in', authArgs: ['auth', 'status'], journeyKey: 'claude' },
  { bin: 'codex', authKind: 'exit-and-text', authArgs: ['login', 'status'], journeyKey: 'codex' },
  { bin: 'agy', authKind: 'nonempty-file', tokenFileExpr: '${ANTIGRAVITY_CLI_HOME:-$HOME/.gemini/antigravity-cli}/antigravity-oauth-token' },
];

const shellQuote = (text: string) => `'${text.replaceAll("'", "'\\''")}'`;

// Builds one read-only bash probe that inspects CLIs and agents.json without launching any adapter.
export function buildHostProbeScript(agentsFileExpr: string): string {
  const lines = [
    'export PATH="$HOME/.local/bin:$HOME/.cargo/bin:$HOME/.dotnet:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin${PATH:+:$PATH}"',
    'probe_cli() {',
    '  local bin=$1 kind=$2 arg1=$3 arg2=$4',
    '  local path',
    '  path=$(command -v "$bin" 2>/dev/null || true)',
    '  if [ -z "$path" ] && [ -x "$HOME/.local/bin/$bin" ]; then path="$HOME/.local/bin/$bin"; fi',
    '  if [ -z "$path" ]; then printf "CLI\\t%s\\tMISSING\\t\\t\\n" "$bin"; return 0; fi',
    '  local ver out rc=0 raw',
    '  ver=$(timeout 5 "$path" --version 2>&1 | head -n 1 | tr "\\t\\r\\n" "   " || true)',
    '  if [ "$kind" = nonempty-file ]; then',
    '    if [ -s "$arg1" ]; then printf "CLI\\t%s\\tFILE_OK\\t%s\\t\\n" "$bin" "$ver"',
    '    else printf "CLI\\t%s\\tFILE_MISSING\\t%s\\tno oauth token file\\n" "$bin" "$ver"; fi',
    '    return 0',
    '  fi',
    '  set +e',
    '  raw=$(timeout 5 "$path" "$arg1" "$arg2" 2>&1)',
    '  rc=$?',
    '  set -e',
    '  out=$(printf "%s" "$raw" | tr "\\t\\r\\n" "   " | cut -c1-400)',
    '  printf "CLI\\t%s\\tRC:%s\\t%s\\t%s\\n" "$bin" "$rc" "$ver" "$out"',
    '}',
  ];
  for (const spec of CLI_PROBES) {
    if (spec.authKind === 'nonempty-file') {
      lines.push(`probe_cli ${shellQuote(spec.bin)} nonempty-file "${spec.tokenFileExpr}" ''`);
    } else {
      const [arg1 = '', arg2 = ''] = spec.authArgs ?? [];
      lines.push(`probe_cli ${shellQuote(spec.bin)} ${shellQuote(spec.authKind)} ${shellQuote(arg1)} ${shellQuote(arg2)}`);
    }
  }
  lines.push(
    `agents_file=${agentsFileExpr}`,
    'if [ ! -f "$agents_file" ]; then',
    '  printf "AGENTS\\tMISSING\\t\\n"',
    'else',
    '  ids=$(node -e \'const fs=require("node:fs");try{const d=JSON.parse(fs.readFileSync(process.argv[1],"utf8"));if(!Array.isArray(d))process.exit(2);console.log(d.map(a=>a&&a.id).filter(Boolean).join(","))}catch{process.exit(2)}\' "$agents_file" 2>/dev/null) && printf "AGENTS\\tOK\\t%s\\n" "$ids" || printf "AGENTS\\tINVALID\\t\\n"',
    'fi',
  );
  return lines.join('\n');
}

function classifyAuth(spec: CliProbeSpec, statusField: string, rawOutput: string): { auth: AuthState; detail?: string } {
  if (statusField === 'MISSING') return { auth: 'MISSING', detail: 'CLI not installed' };
  const detail = rawOutput.trim() || undefined;
  if (spec.authKind === 'nonempty-file') {
    return statusField === 'FILE_OK' ? { auth: 'SIGNED IN' } : { auth: 'NOT SIGNED IN', detail };
  }
  const rcMatch = /^RC:(\d+)$/.exec(statusField);
  const rc = rcMatch ? Number(rcMatch[1]) : 1;
  if (spec.authKind === 'json-logged-in') {
    try {
      const parsed = JSON.parse(rawOutput) as { loggedIn?: unknown };
      if (parsed && typeof parsed.loggedIn === 'boolean') {
        return parsed.loggedIn ? { auth: 'SIGNED IN' } : { auth: 'NOT SIGNED IN', detail };
      }
    } catch { }
    if (rc === 0 && !/not logged in|"loggedIn"\s*:\s*false/i.test(rawOutput)) return { auth: 'SIGNED IN' };
    return { auth: 'NOT SIGNED IN', detail };
  }
  if (rc === 0 && /logged in/i.test(rawOutput) && !/not logged in/i.test(rawOutput)) {
    return { auth: 'SIGNED IN' };
  }
  return { auth: 'NOT SIGNED IN', detail };
}

export function parseHostProbeOutput(output: string): HostStatus {
  const byCli = new Map<string, CliStatus>();
  let agentIds: string[] = [];
  let agentsFileStatus: HostStatus['agentsFileStatus'] = 'missing';
  const specByBin = new Map(CLI_PROBES.map(spec => [spec.bin, spec]));

  for (const line of output.split('\n')) {
    if (!line.trim()) continue;
    const parts = line.split('\t');
    if (parts[0] === 'CLI' && parts.length >= 4) {
      const [, bin, statusField, versionRaw, rawOutput = ''] = parts;
      const spec = specByBin.get(bin);
      if (!spec) continue;
      const version = versionRaw.trim() || null;
      const { auth, detail } = classifyAuth(spec, statusField, rawOutput);
      byCli.set(bin, { cli: bin, version, auth, ...(detail ? { detail } : {}) });
    } else if (parts[0] === 'AGENTS') {
      const state = parts[1];
      if (state === 'OK') {
        agentsFileStatus = 'ok';
        agentIds = (parts[2] ?? '').split(',').map(id => id.trim()).filter(Boolean);
      } else if (state === 'INVALID') {
        agentsFileStatus = 'invalid';
        agentIds = [];
      } else {
        agentsFileStatus = 'missing';
        agentIds = [];
      }
    }
  }

  const clis = CLI_PROBES.map(spec => byCli.get(spec.bin) ?? { cli: spec.bin, version: null, auth: 'MISSING' as const });
  return { clis, agentIds, agentsFileStatus };
}

export async function collectHostStatus(
  target: { kind: 'local'; agentsFile: string } | { kind: 'remote'; sshHost: string; remoteAgentsRelPath: string },
  runCommand: (tool: string, args: string[]) => Promise<string> = async (tool, args) =>
    (await exec(tool, args, { encoding: 'utf8', timeout: 20_000 })).stdout,
): Promise<HostStatus> {
  const agentsExpr = target.kind === 'local'
    ? shellQuote(target.agentsFile)
    : `"$HOME/${target.remoteAgentsRelPath.replaceAll('"', '\\"')}"`;
  const script = buildHostProbeScript(agentsExpr);
  try {
    const stdout = target.kind === 'local'
      ? await runCommand('bash', ['-c', script])
      : await runCommand('ssh', ['-o', 'BatchMode=yes', target.sshHost, ['bash', '-lc', script].map(shellQuote).join(' ')]);
    return parseHostProbeOutput(stdout);
  } catch {
    return {
      clis: CLI_PROBES.map(spec => ({ cli: spec.bin, version: null, auth: 'MISSING' as const, detail: 'probe unavailable' })),
      agentIds: [],
      agentsFileStatus: 'missing',
    };
  }
}

export function blockedFromHostStatus(local: HostStatus, remote: HostStatus): Record<string, string> {
  const blocked: Record<string, string> = {};
  const journeyKeys = new Map(CLI_PROBES.filter(spec => spec.journeyKey).map(spec => [spec.bin, spec.journeyKey!]));
  for (const [machine, host] of [['local', local], ['workbox-test', remote]] as const) {
    for (const item of host.clis) {
      const key = journeyKeys.get(item.cli);
      if (!key || item.auth === 'SIGNED IN') continue;
      blocked[`${key}@${machine}`] = item.auth === 'MISSING'
        ? `${item.cli} CLI is missing`
        : `login check failed: ${item.detail ?? item.auth}`;
    }
  }
  return blocked;
}

function formatCliEntry(item: CliStatus): string {
  if (item.auth === 'MISSING') return `${item.cli} MISSING`;
  const version = item.version ? ` ${item.version}` : '';
  return `${item.cli}${version} (${item.auth})`;
}

function formatAgentIds(host: HostStatus): string {
  if (host.agentsFileStatus === 'missing') return '(missing)';
  if (host.agentsFileStatus === 'invalid') return '(invalid json)';
  return host.agentIds.length ? host.agentIds.join(', ') : '(empty)';
}

export function formatBenchBanner(input: BannerInput): string {
  const unitName = input.remoteUnit.endsWith('.service') ? input.remoteUnit : `${input.remoteUnit}.service`;
  const buildLabel = input.release ? 'release (embedded web/build)' : 'debug';
  return [
    '=== Assembly Bench Summary ===',
    `Mode:               --${input.mode} | ${buildLabel}`,
    `Profile:            ${input.profile}`,
    `Local API:          ${input.api} (DISPLAY=${input.display})`,
    `Remote target:      ${input.remoteHost}:${input.remotePort} (${unitName})`,
    `Local CLIs:         ${input.local.clis.map(formatCliEntry).join(' | ')}`,
    `Remote CLIs:        ${input.remote.clis.map(formatCliEntry).join(' | ')}`,
    `Local agents.json:  ${formatAgentIds(input.local)}`,
    `Remote agents.json: ${formatAgentIds(input.remote)}`,
    '==============================',
  ].join('\n');
}
