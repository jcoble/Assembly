// Runs one journey for one case (an agent on a machine) in the bench's window, and writes what a person needs to judge
// it in a minute: report.md (each step, ok or failed, and for a failure what was expected and what the rows showed),
// result.json, the case's video, app-log.txt (the backend log from the case's start) and on a failure a screenshot.
//   node scripts/journeys/<name>.ts <claude|codex> <local|workbox-test> <output folder>
// It reads the bench's state (bench.sh up). A provider failure is BLOCKED, never FAIL. Whatever happens, a run this
// journey started is stopped and its end awaited before the sockets close.
import { randomBytes, randomUUID } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, renameSync, statSync, unlinkSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import * as ax from './ax.ts';
import { startVideo, shot, type Video } from './record.ts';
import { describe, openRows, type Row, type RowFeed } from './rows.ts';
import { connectSocket } from './socket.ts';
import { isLimit, providerBlock } from './verdict.ts';
import { sliceVideo, type StepEntry } from './video-slice.ts';

export type Agent = 'claude' | 'codex';
export type Machine = 'local' | 'workbox-test';
export type BenchState = {
  sourceCommit: string; servedCommit?: string; api: string; tokenFile: string; display: string; dbusAddress: string; appLog: string;
  mode?: 'ready' | 'fresh'; release?: boolean;
  projects: Record<Machine, { id: string; path: string }>; blocked: Record<string, string>;
};
type Step = { what: string; ok: boolean; ms: number; seen?: string };
export type Result = { case: string; state: 'PASS' | 'FAIL' | 'BLOCKED'; reason: string; steps: Step[] };

export type Journey = {
  agent: Agent; machine: Machine; marker: string;
  /** Makes a session for this case's project, opens it in the window and gives the chat focus; its rows follow. */
  openSession(): Promise<RowFeed>;
  type(id: string, text: string): Promise<void>;
  click(id: string): Promise<void>;
  expectVisible(id: string, seconds?: number): Promise<void>;
  expectGone(id: string, seconds?: number): Promise<void>;
  step<T>(what: string, act: () => Promise<T>): Promise<T>;
  check(what: string, ok: boolean, seen: string): void;
};

class Failed extends Error {
  readonly seen: string;
  constructor(what: string, seen: string) { super(`${what}: ${seen}`); this.seen = seen; }
}

export function benchState(path = process.env.BENCH_STATE): BenchState {
  if (!path) throw new Error('BENCH_STATE is not set; run scripts/bench.sh up');
  return JSON.parse(readFileSync(path, 'utf8'));
}

const atomic = (file: string, text: string) => { writeFileSync(file + '.new', text); renameSync(file + '.new', file); };

function report(name: string, result: Result, rows: Row[], chapterIndex = ''): string {
  const lines = [`# ${name}: ${result.case}`, '', `**${result.state}**${result.reason ? `: ${result.reason}` : ''}`, '', '## Steps', ''];
  for (const step of result.steps) {
    lines.push(`- ${step.ok ? 'ok  ' : 'FAIL'} ${step.what} (${(step.ms / 1000).toFixed(1)} s)`);
    if (step.seen) lines.push('', '```', step.seen, '```', '');
  }
  if (chapterIndex.trim()) lines.push('', '## Video Chapters', '', chapterIndex.trim());
  lines.push('', '## Rows of the session', '', '```', ...rows.map(describe), '```');
  if (result.state === 'FAIL') lines.push('', 'Also here: fail.png (the window when it failed; for a failure before the session opened, the window as it was), app-log.txt, video.mp4.');
  return lines.join('\n') + '\n';
}

async function once(name: string, agent: Agent, machine: Machine, out: string, body: (j: Journey) => Promise<void>): Promise<Result> {
  const bench = benchState();
  const token = readFileSync(bench.tokenFile, 'utf8').match(/^ASSEMBLY_TOKEN=(.*)$/m)?.[1];
  if (!token) throw new Error('no backend token in the bench token file');
  const kase = `${agent} on ${machine}`;
  // The backend log is shared by every case and run on the lane: a failure report shows only what this case added.
  let logStart = 0;
  try { logStart = statSync(bench.appLog).size; } catch {}
  const result: Result = { case: kase, state: 'PASS', reason: '', steps: [] };
  const control = new AbortController();
  const stop = () => control.abort(new Error('interrupted'));
  process.once('SIGINT', stop); process.once('SIGTERM', stop);
  // The socket outlives an interruption: Stop goes through it after the journey is stopped.
  const socket = await connectSocket(bench.api, token, { signal: new AbortController().signal });
  let video: Video | undefined;
  let feed: RowFeed | undefined;
  let session: string | undefined;
  const rawVideo = join(out, 'raw.mp4');
  const finalVideo = join(out, 'video.mp4');
  const stepsFile = join(out, 'steps.jsonl');
  const chaptersFile = join(out, 'chapters.md');
  const stepLog: StepEntry[] = [];
  const flushSteps = () => atomic(stepsFile, stepLog.map(s => JSON.stringify(s)).join('\n') + (stepLog.length ? '\n' : ''));
  const interrupted = new Promise<never>((_, reject) => control.signal.addEventListener('abort', () => reject(new Failed('interrupted', 'the journey was stopped (signal)')), { once: true }));
  interrupted.catch(() => {});
  const j: Journey = {
    agent, machine, marker: `GUAVA-${randomBytes(2).toString('hex').toUpperCase()}`,
    async openSession() {
      const project = bench.projects[machine];
      const created = await socket.call('sessions', 'create', { agent, clientId: randomUUID(), projectId: project.id, ...(machine === 'local' ? {} : { machine }) });
      session = created?.sessionId;
      if (typeof session !== 'string') throw new Failed('the session was made', JSON.stringify(created));
      feed = openRows(bench.api, token, session);
      await ax.focusSessions();
      // The rail draws only the rows on screen, so the search narrows it to the bench project's sessions.
      await ax.type('sessions.search', 'notes');
      await ax.click(`rows.session.${session}`);
      await ax.focusChat();
      return feed;
    },
    type: (id, text) => ax.type(id, text),
    click: id => ax.click(id),
    async expectVisible(id, seconds = 15) { await ax.waitFor(id, true, false, seconds); },
    async expectGone(id, seconds = 15) { await ax.waitFor(id, false, false, seconds); },
    async step(what, act) {
      const started = Date.now();
      const t0 = video?.startedAtMs ?? started;
      const startMs = Math.max(0, started - t0);
      const index = stepLog.length + 1;
      try {
        const value = await Promise.race([act(), interrupted]);
        const ended = Date.now();
        result.steps.push({ what, ok: true, ms: ended - started });
        stepLog.push({ index, label: what, ok: true, startMs, endMs: Math.max(startMs, ended - t0) });
        flushSteps();
        return value;
      } catch (error) {
        const ended = Date.now();
        const seen = error instanceof Failed ? error.seen : (error as Error).message;
        result.steps.push({ what, ok: false, ms: ended - started, seen });
        stepLog.push({ index, label: what, ok: false, startMs, endMs: Math.max(startMs, ended - t0) });
        flushSteps();
        throw new Failed(what, seen);
      }
    },
    check(what, ok, seen) {
      result.steps.push({ what, ok, ms: 0, ...(ok ? {} : { seen }) });
      if (!ok) throw new Failed(what, seen);
    }
  };
  try {
    video = await startVideo(rawVideo, bench.display);
    await body(j);
  } catch (error) {
    const blocked = providerBlock(feed?.all() ?? []);
    if (blocked) { result.state = 'BLOCKED'; result.reason = `provider: ${blocked}`; }
    else { result.state = 'FAIL'; result.reason = (error as Error).message.split('\n')[0]!; }
    if (result.state === 'FAIL') try { shot(join(out, 'fail.png')); } catch {}
  } finally {
    // Never leave the agent working: stop every run of this session that hasn't ended, and wait for its end before
    // closing anything. A run is known from its user row too, so a message whose turn is still starting (or waiting
    // for the current one, as a steer that missed its turn does) is stopped as well.
    const rows = feed?.all() ?? [];
    const ended = (run: string) => rows.some(row => row.kind === 'turn' && row.runId === run && row.payload?.state !== 'started');
    const running = [...new Set(rows.filter(row => (row.kind === 'turn' || row.kind === 'user') && row.runId).map(row => row.runId!))].filter(run => !ended(run));
    for (const run of running) {
      try {
        await socket.call('send', 'stop', { runId: run, session });
        await feed!.waitFor(`run ${run} to end after Stop`, row => row.kind === 'turn' && row.runId === run && row.payload?.state !== 'started', 60);
        result.steps.push({ what: `stopped run ${run} left going`, ok: true, ms: 0 });
      } catch (error) { result.steps.push({ what: `stop run ${run} left going`, ok: false, ms: 0, seen: (error as Error).message }); }
    }
    await video?.stop();
    flushSteps();
    let chapterIndex = '';
    if (video && existsSync(rawVideo)) {
      try {
        const sliced = await sliceVideo({
          rawPath: rawVideo,
          outPath: finalVideo,
          stepsPath: stepLog.length > 0 ? stepsFile : undefined,
          chaptersMdPath: chaptersFile,
          maxSeconds: 120,
        });
        chapterIndex = sliced.chaptersMarkdown;
        try { unlinkSync(rawVideo); } catch {}
      } catch (err) {
        chapterIndex = `_Video slicing failed (${(err as Error).message}); raw recording kept at \`raw.mp4\`._`;
      }
    }
    await feed?.close();
    await socket.close();
    process.off('SIGINT', stop); process.off('SIGTERM', stop);
    try {
      const log = readFileSync(bench.appLog);
      writeFileSync(join(out, 'app-log.txt'), log.subarray(logStart <= log.length ? logStart : 0));
    } catch {}
    atomic(join(out, 'result.json'), JSON.stringify(result, null, 2) + '\n');
    atomic(join(out, 'report.md'), report(name, result, feed?.all() ?? [], chapterIndex));
  }
  return result;
}

/** The journey's entry: one case from the command line, run once more when a rate or usage limit blocked it. */
export async function journey(name: string, body: (j: Journey) => Promise<void>): Promise<void> {
  const [agent, machine, out] = process.argv.slice(2) as [Agent, Machine, string];
  if (!['claude', 'codex'].includes(agent) || !['local', 'workbox-test'].includes(machine) || !out)
    throw new Error('usage: <journey>.ts <claude|codex> <local|workbox-test> <output folder>');
  mkdirSync(out, { recursive: true });
  let result = await once(name, agent, machine, out, body);
  if (result.state === 'BLOCKED' && isLimit(result.reason)) result = await once(name, agent, machine, out, body);
  console.log(`${result.state} ${result.case}${result.reason ? `: ${result.reason}` : ''}`);
  process.exitCode = result.state === 'PASS' ? 0 : result.state === 'BLOCKED' ? 3 : 1;
}
