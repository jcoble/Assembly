// The socket half of `scripts/bench.sh up`: verifies both the local backend and the lane's Workbox Test host,
// wires the machine + local/remote projects in --ready mode (leaving the DB completely empty in --fresh mode),
// probes local & remote CLIs/agents.json (read-only), prints the startup summary banner, and writes BENCH_STATE.
import { execFile, spawn } from 'node:child_process';
import { once } from 'node:events';
import { appendFileSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { createServer, type AddressInfo } from 'node:net';
import { dirname, join } from 'node:path';
import { promisify } from 'node:util';
import { waitForWelcome } from '../wait-welcome.ts';
import { blockedFromHostStatus, collectHostStatus, formatBenchBanner } from './bench-banner.ts';
import type { BenchState, Machine } from './journey.ts';
import { connectSocket } from './socket.ts';

const exec = promisify(execFile);
const env = (name: string) => { const value = process.env[name]; if (!value) throw new Error(`${name} is not set`); return value; };
const run = async (tool: string, args: string[]) => (await exec(tool, args, { encoding: 'utf8' })).stdout.trim();
const quote = (text: string) => `'${text.replaceAll("'", "'\\''")}'`;
// A script and its arguments on Workbox Test, each quoted once for the remote shell.
const remote = (script: string, ...args: string[]) =>
  run('ssh', ['-o', 'BatchMode=yes', 'workbox-test', ['bash', '-lc', script, '_', ...args].map(quote).join(' ')]);

async function freePort(): Promise<number> {
  const server = createServer();
  await new Promise<void>((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve); });
  const port = (server.address() as AddressInfo).port;
  await new Promise<void>(resolve => server.close(() => resolve()));
  return port;
}

async function throughTunnel<T>(boxPort: number, use: (base: string) => Promise<T>): Promise<T> {
  const port = await freePort();
  const ssh = spawn('ssh', ['-N', '-n', '-o', 'BatchMode=yes', '-o', 'ExitOnForwardFailure=yes',
    '-L', `127.0.0.1:${port}:127.0.0.1:${boxPort}`, 'workbox-test'], { stdio: 'ignore' });
  appendFileSync(env('BENCH_PIDS'), `tunnel=${ssh.pid}\n`);
  const exited = once(ssh, 'exit');
  try { return await use(`http://127.0.0.1:${port}`); }
  finally { if (ssh.exitCode === null && ssh.signalCode === null) { ssh.kill(); await exited; } }
}

const mode = (process.env.BENCH_MODE === 'fresh' ? 'fresh' : 'ready') as 'ready' | 'fresh';
const release = process.env.BENCH_RELEASE === '1' || process.env.BENCH_RELEASE === 'true';
const api = `http://127.0.0.1:${env('DESKTOP_PORT')}`;
const tokenFile = env('TOKEN_FILE');
const token = readFileSync(tokenFile, 'utf8').match(/^ASSEMBLY_TOKEN=(.*)$/m)?.[1];
if (!token) throw new Error(`no ASSEMBLY_TOKEN in ${tokenFile}`);
const sourceCommit = await run('git', ['rev-parse', 'HEAD']);
const boxPort = Number(env('BOX_PORT'));
const boxTokenFile = env('BOX_TOKEN_FILE');
const boxData = env('BOX_DATA');
const boxUnit = process.env.BOX_UNIT || boxData;
const profile = process.env.BENCH_PROFILE || dirname(env('BENCH_APP_LOG'));

console.log(`local backend: ${await waitForWelcome({ name: 'the local backend', base: api, commit: sourceCommit, seconds: 60 }, token)}`);

// The Workbox Test host is verified through our own temporary tunnel in both --ready and --fresh modes
// without saving anything into the local DB during --fresh runs.
const boxToken = await remote('sed -n "s/^ASSEMBLY_TOKEN=//p" ~/"$1"', boxTokenFile);
const servedCommit = await throughTunnel(boxPort, base => waitForWelcome(
  { name: 'the Workbox Test host (through the tunnel)', base, commit: sourceCommit, seconds: 60 }, boxToken));
console.log(`Workbox Test host: ${servedCommit}`);

const projects = {} as BenchState['projects'];
if (mode === 'ready') {
  const control = new AbortController();
  const socket = await connectSocket(api, token, { signal: control.signal });
  try {
    const box = { name: 'workbox-test', ssh: 'workbox-test', port: boxPort, tokenFile: boxTokenFile };
    await socket.call('machines', 'set', box);
    const connected = await socket.call('machines', 'connect', { machine: box.name });
    if (!connected?.reachable) throw new Error(`Workbox Test is unreachable: ${connected?.reason ?? 'no reason given'}`);

    // A tiny repo to work in, on each machine, made once.
    const makeRepo = '[ -d "$1/.git" ] || { mkdir -p "$1" && cd "$1" && git init -q && echo notes > README && git add README && git -c user.name=bench -c user.email=bench@example.invalid commit -qm notes; }';
    const localRepo = `${env('DATA')}/fixtures/notes-repo`;
    await run('bash', ['-c', makeRepo, '_', localRepo]);
    const boxRepo = `${await remote('echo $HOME')}/${boxData}/fixtures/notes-repo`;
    await remote(makeRepo, boxRepo);
    for (const [machine, path] of [['local', localRepo], ['workbox-test', boxRepo]] as [Machine, string][]) {
      const added = await socket.call('projects', 'add', { machine, path });
      projects[machine] = { id: added.project.id, path };
      console.log(`project on ${machine}: ${path}`);
    }
  } finally {
    await socket.close();
  }
} else {
  console.log('fresh profile: skipped saved machine and fixture project wiring');
}

const [localHost, remoteHost] = await Promise.all([
  collectHostStatus({ kind: 'local', agentsFile: join(profile, 'agents.json') }),
  collectHostStatus({ kind: 'remote', sshHost: 'workbox-test', remoteAgentsRelPath: `${boxData}/serve/agents.json` }),
]);
const blocked = blockedFromHostStatus(localHost, remoteHost);
for (const [key, reason] of Object.entries(blocked)) {
  console.log(`BLOCKED: provider: ${key}: ${reason}`);
}

const state: BenchState = {
  sourceCommit, servedCommit, api, tokenFile, display: env('BENCH_DISPLAY'), dbusAddress: env('BENCH_DBUS'),
  appLog: env('BENCH_APP_LOG'), mode, release, projects, blocked,
};
const file = env('BENCH_STATE');
writeFileSync(`${file}.new`, JSON.stringify(state, null, 2) + '\n');
renameSync(`${file}.new`, file);

console.log(formatBenchBanner({
  mode,
  release,
  profile,
  api,
  display: env('BENCH_DISPLAY'),
  remoteHost: 'workbox-test',
  remotePort: boxPort,
  remoteUnit: boxUnit,
  local: localHost,
  remote: remoteHost,
}));
