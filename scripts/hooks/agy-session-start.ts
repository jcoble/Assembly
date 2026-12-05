#!/usr/bin/env node
// Antigravity SessionStart hook (.agents/hooks.json): injects a compact (<1KB) universal
// Assembly repo invariant card with detected repo, branch, and TSK-XXXX context.
import { execFileSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { basename, dirname } from 'node:path';
import { pathToFileURL } from 'node:url';

export interface SessionStartPayload {
  conversationId?: string;
  workspacePaths?: string[];
  transcriptPath?: string;
  cwd?: string;
  modelName?: string;
}

export interface SessionStartOutput {
  injectSteps: Array<{
    systemMessage: {
      systemMessage: string;
    };
  }>;
}

export const LIVE_RUNBOOK_UUID = '423394b0-689d-8162-a713-edfbe445d450';
export const LIVE_RUNBOOK_URL = 'https://app.notion.com/p/423394b0689d8162a713edfbe445d450';

function tryGit(cwd: string, args: string[]): string {
  try {
    return execFileSync('git', ['-C', cwd, ...args], {
      encoding: 'utf8',
      timeout: 2000,
      stdio: ['ignore', 'pipe', 'ignore']
    }).trim();
  } catch {
    return '';
  }
}

function resolveWorkDir(payload: SessionStartPayload): string {
  if (payload.cwd && existsSync(payload.cwd)) return payload.cwd;
  for (const candidate of payload.workspacePaths ?? []) {
    if (candidate && existsSync(candidate)) return candidate;
  }
  return process.cwd();
}

function detectTaskId(...sources: string[]): string {
  for (const src of sources) {
    const match = /\b(TSK-\d+)\b/i.exec(src);
    if (match) return match[1].toUpperCase();
  }
  return '';
}

export function evaluateSessionStart(payload: SessionStartPayload): SessionStartOutput {
  const dir = resolveWorkDir(payload);
  const top = tryGit(dir, ['rev-parse', '--show-toplevel']);
  const common = top ? tryGit(top, ['rev-parse', '--path-format=absolute', '--git-common-dir']) : '';
  const branch = top ? tryGit(top, ['branch', '--show-current']) || '(detached)' : '(no git)';
  const repo = common ? basename(dirname(common)) : top ? basename(top) : basename(dir) || 'Assembly';
  const task = detectTaskId(branch, top, dir, ...(payload.workspacePaths ?? []));

  const header = `[Assembly Context] Repo: ${repo} | Branch: ${branch}${task ? ` | Task: ${task}` : ''}`;
  const card = [
    header,
    'Universal invariants:',
    '- Notion is the sole source of truth: put specs, plans, matrices, and handoffs in Notion (never in repo docs or brain/ outside brain/<id>/scratch/). Title tasks `[TSK-XXXX] - <Title>` with Project=Assembly, valid Status (`To Do`/`Doing`), and a populated body.',
    `- Live Runbook: ${LIVE_RUNBOOK_URL} (${LIVE_RUNBOOK_UUID}).`,
    '- Zero live data or live hosts: never write ~/assembly-dotnet or SSH to live workbox/agent-workbox (remote tests use `workbox-test` only).',
    '- Zero verification workarounds: verify in the real window/backend; never bypass hooks (`--no-verify`), locked paths, or verify receipts.',
    '- Code & tests: source files <= 600 lines, TypeScript-only scripts, 3-Kind tests only (never alter kept assertions without `TEST-CHANGE:`).'
  ].join('\n');

  return {
    injectSteps: [{ systemMessage: { systemMessage: card } }]
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let raw = '';
  for await (const chunk of process.stdin) raw += chunk;
  try {
    const payload = raw.trim() ? (JSON.parse(raw) as SessionStartPayload) : {};
    process.stdout.write(JSON.stringify(evaluateSessionStart(payload)) + '\n');
  } catch {
    process.stdout.write(JSON.stringify(evaluateSessionStart({})) + '\n');
  }
}
