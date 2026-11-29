/**
 * Pure data shapes, parsers, serializers, environment-variable quoting, validation,
 * and state derivation for Project Actions (the Run panel).
 *
 * Split from `projectActionsStore.svelte.ts` to keep every file well under the 600-line limit
 * and testable in plain Node with zero Svelte runes or DOM dependencies.
 */

export interface ProjectActionEnvVar {
  key: string;
  value: string;
}

export interface ProjectActionDefinition {
  id: string;
  name: string;
  script: string;
  cwd: string;
  machine?: string;
  env?: ProjectActionEnvVar[];
  keybinding?: string;
  previewUrl?: string;
  runOnWorktreeCreation?: boolean;
  openPreviewOnRun?: boolean;
}

export interface ProjectActionRunRecord {
  /** Backend terminal id (qualified when running on a remote machine). */
  ownedId: string;
  stackId: string;
  /** Standalone Run session id created via `sessions/createRunSession`. */
  sessionId?: string | null;
  /** Remote machine name, or null/omitted for local. */
  machine?: string | null;
  startedAt: number;
  exited: boolean;
  exitCode: number | null;
  signal: string | null;
}

export interface ProjectActionProcess {
  pid: number;
  port: number;
  command: string;
  cwd: string;
  machine?: string | null;
}

export type ProjectActionState = 'stopped' | 'starting' | 'running' | 'failed';

export interface ProjectActionStatus {
  state: ProjectActionState;
  ports: number[];
  processes: ProjectActionProcess[];
  exitCode: number | null;
  signal: string | null;
}

export interface ProjectActionRow extends ProjectActionStatus {
  definition: ProjectActionDefinition;
  ownedId: string | null;
  statusLabel: string;
}

export interface ProjectActionDraft {
  name: string;
  script: string;
  cwd: string;
  machine?: string;
  env?: ProjectActionEnvVar[];
  keybinding?: string;
  previewUrl?: string;
  runOnWorktreeCreation?: boolean;
  openPreviewOnRun?: boolean;
}

export const STORAGE_WRITE_FAILED_MESSAGE =
  'This run configuration could not be saved to the Assembly database.';

const ENV_NAME = /^[A-Za-z_][A-Za-z0-9_]*$/;

function trimmedString(value: unknown): string {
  return typeof value === 'string' ? value.trim() : '';
}

function finiteNumber(value: unknown): number {
  return typeof value === 'number' && Number.isFinite(value) ? value : 0;
}

function isEnvName(value: string): boolean {
  return ENV_NAME.test(value);
}

function unquote(value: string): string {
  if (value.length < 2) return value;
  const first = value[0];
  const last = value[value.length - 1];
  if ((first === '"' || first === "'") && first === last) return value.slice(1, -1);
  return value;
}

function parseArrayInput(raw: unknown): unknown[] {
  if (Array.isArray(raw)) return raw;
  if (typeof raw !== 'string' || raw.trim() === '') return [];
  try {
    const parsed: unknown = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed : [];
  } catch {
    return [];
  }
}

function parseEnvList(value: unknown): ProjectActionEnvVar[] {
  if (!Array.isArray(value)) return [];
  const seen = new Set<string>();
  const variables: ProjectActionEnvVar[] = [];
  for (const entry of value) {
    if (typeof entry !== 'object' || entry === null) continue;
    const row = entry as Record<string, unknown>;
    const key = trimmedString(row.key);
    if (!key || !isEnvName(key) || seen.has(key)) continue;
    seen.add(key);
    variables.push({ key, value: typeof row.value === 'string' ? row.value : '' });
  }
  return variables;
}

export function parseProjectActionDefinitions(raw: unknown): ProjectActionDefinition[] {
  const seen = new Set<string>();
  const definitions: ProjectActionDefinition[] = [];
  for (const entry of parseArrayInput(raw)) {
    if (typeof entry !== 'object' || entry === null) continue;
    const row = entry as Record<string, unknown>;
    const id = trimmedString(row.id);
    const name = trimmedString(row.name);
    const script = trimmedString(row.script);
    const cwd = trimmedString(row.cwd);
    if (!id || !name || !script || !cwd) continue;
    if (seen.has(id)) continue;
    seen.add(id);
    const definition: ProjectActionDefinition = { id, name, script, cwd };
    const machine = trimmedString(row.machine);
    if (machine && machine !== 'local') definition.machine = machine;
    const env = parseEnvList(row.env);
    if (env.length > 0) definition.env = env;
    const keybinding = trimmedString(row.keybinding);
    if (keybinding) definition.keybinding = keybinding;
    const previewUrl = trimmedString(row.previewUrl);
    if (previewUrl) definition.previewUrl = previewUrl;
    if (row.runOnWorktreeCreation === true) definition.runOnWorktreeCreation = true;
    if (row.openPreviewOnRun === true) definition.openPreviewOnRun = true;
    definitions.push(definition);
  }
  return definitions;
}

export function toPersistedDefinitions(
  definitions: readonly ProjectActionDefinition[]
): Record<string, unknown>[] {
  return definitions.map((definition) => {
    const env = definition.env ?? [];
    const row: Record<string, unknown> = {
      id: definition.id,
      name: definition.name,
      script: definition.script,
      cwd: definition.cwd
    };
    const machine = (definition.machine ?? '').trim();
    if (machine && machine !== 'local') row.machine = machine;
    if (env.length > 0) row.env = env.map((entry) => ({ key: entry.key, value: entry.value }));
    const keybinding = (definition.keybinding ?? '').trim();
    if (keybinding) row.keybinding = keybinding;
    const previewUrl = (definition.previewUrl ?? '').trim();
    if (previewUrl) row.previewUrl = previewUrl;
    if (definition.runOnWorktreeCreation === true) row.runOnWorktreeCreation = true;
    if (definition.openPreviewOnRun === true) row.openPreviewOnRun = true;
    return row;
  });
}

export function readEnvLines(text: string | null | undefined): {
  variables: ProjectActionEnvVar[];
  unreadable: string[];
} {
  const variables: ProjectActionEnvVar[] = [];
  const unreadable: string[] = [];
  const positionOf = new Map<string, number>();
  for (const rawLine of String(text ?? '').split('\n')) {
    const line = rawLine.trim();
    if (line === '' || line.startsWith('#')) continue;
    const body = line.startsWith('export ') ? line.slice('export '.length).trim() : line;
    const split = body.indexOf('=');
    if (split <= 0) {
      unreadable.push(line);
      continue;
    }
    const key = body.slice(0, split).trim();
    if (!isEnvName(key)) {
      unreadable.push(line);
      continue;
    }
    const value = unquote(body.slice(split + 1).trim());
    const existing = positionOf.get(key);
    if (existing === undefined) {
      positionOf.set(key, variables.length);
      variables.push({ key, value });
    } else {
      variables[existing] = { key, value };
    }
  }
  return { variables, unreadable };
}

export function formatEnvLines(env: readonly ProjectActionEnvVar[] | null | undefined): string {
  return (env ?? []).map((entry) => `${entry.key}=${entry.value}`).join('\n');
}

function shellQuote(value: string): string {
  return `'${value.split("'").join("'\\''")}'`;
}

export function commandWithEnv(
  script: string,
  env: readonly ProjectActionEnvVar[] | null | undefined
): string {
  const command = script.trim();
  const prefix = (env ?? [])
    .filter((entry) => isEnvName(entry.key))
    .map((entry) => `${entry.key}=${shellQuote(entry.value)}`)
    .join(' ');
  return prefix ? `${prefix} ${command}` : command;
}

export function parseProjectActionRuns(raw: unknown): ProjectActionRunRecord[] {
  const seen = new Set<string>();
  const runs: ProjectActionRunRecord[] = [];
  for (const entry of parseArrayInput(raw)) {
    if (typeof entry !== 'object' || entry === null) continue;
    const row = entry as Record<string, unknown>;
    const ownedId = trimmedString(row.ownedId);
    const stackId = trimmedString(row.stackId);
    if (!ownedId || !stackId || seen.has(ownedId)) continue;
    seen.add(ownedId);
    const sessionId = trimmedString(row.sessionId) || null;
    const machine = trimmedString(row.machine);
    const record: ProjectActionRunRecord = {
      ownedId,
      stackId,
      startedAt: finiteNumber(row.startedAt),
      exited: row.exited === true,
      exitCode:
        typeof row.exitCode === 'number' && Number.isFinite(row.exitCode) ? row.exitCode : null,
      signal: trimmedString(row.signal) || null
    };
    if (sessionId) record.sessionId = sessionId;
    if (machine && machine !== 'local') record.machine = machine;
    runs.push(record);
  }
  return runs;
}

export function toPersistedRuns(
  runs: readonly ProjectActionRunRecord[]
): Record<string, unknown>[] {
  return runs.map((run) => {
    const row: Record<string, unknown> = {
      ownedId: run.ownedId,
      stackId: run.stackId,
      startedAt: run.startedAt,
      exited: run.exited,
      exitCode: run.exitCode,
      signal: run.signal
    };
    if (run.sessionId) row.sessionId = run.sessionId;
    if (run.machine && run.machine !== 'local') row.machine = run.machine;
    return row;
  });
}

export function folderName(path: string | null | undefined): string {
  if (!path) return '';
  const parts = path.split('/').filter(Boolean);
  return parts[parts.length - 1] ?? '';
}

export function isInsideRoot(cwd: string, root: string): boolean {
  const folder = (cwd ?? '').replace(/\/+$/, '');
  const base = (root ?? '').replace(/\/+$/, '');
  if (!base) return true;
  return folder === base || folder.startsWith(`${base}/`);
}

export function describeProjectActionProblem(draft: ProjectActionDraft): string | null {
  if (!draft.name.trim()) return 'Give this run configuration a name first.';
  if (!draft.script.trim()) return 'Type the command it should run.';
  if (!draft.cwd.trim()) return 'Say which folder it should run in.';
  return null;
}

export function buildProjectActionFromDraft(
  id: string,
  draft: ProjectActionDraft
): ProjectActionDefinition {
  const cwd = draft.cwd.trim().replace(/(.)\/+$/, '$1');
  const definition: ProjectActionDefinition = {
    id,
    name: draft.name.trim(),
    script: draft.script.trim(),
    cwd
  };
  const machine = (draft.machine ?? '').trim();
  if (machine && machine !== 'local') definition.machine = machine;
  const env = (draft.env ?? [])
    .filter((entry) => isEnvName(entry.key.trim()))
    .map((entry) => ({ key: entry.key.trim(), value: entry.value }));
  if (env.length > 0) definition.env = env;
  const keybinding = (draft.keybinding ?? '').trim();
  if (keybinding) definition.keybinding = keybinding;
  const previewUrl = (draft.previewUrl ?? '').trim();
  if (previewUrl) definition.previewUrl = previewUrl;
  if (draft.runOnWorktreeCreation === true) definition.runOnWorktreeCreation = true;
  if (draft.openPreviewOnRun === true) definition.openPreviewOnRun = true;
  return definition;
}

export function mintProjectActionId(): string {
  const random = globalThis.crypto?.randomUUID?.();
  return random ? `stack-${random}` : `stack-${Date.now()}-${Math.random().toString(36).slice(2)}`;
}

export function projectActionProcessesFor(
  definition: { cwd: string; machine?: string },
  processes: readonly ProjectActionProcess[]
): ProjectActionProcess[] {
  const root = definition.cwd.replace(/\/+$/, '');
  if (!root) return [];
  const defMachine = (definition.machine ?? '').trim() || 'local';
  return processes.filter((process) => {
    const procMachine = (process.machine ?? '').trim() || 'local';
    if (procMachine !== defMachine) return false;
    const cwd = (process.cwd ?? '').replace(/\/+$/, '');
    return cwd === root || cwd.startsWith(`${root}/`);
  });
}

export function deriveProjectActionState(
  definition: { cwd: string; machine?: string },
  run: ProjectActionRunRecord | null | undefined,
  processes: readonly ProjectActionProcess[]
): ProjectActionStatus {
  if (!run) {
    return { state: 'stopped', ports: [], processes: [], exitCode: null, signal: null };
  }
  if (run.exited) {
    const failed = (run.exitCode !== null && run.exitCode !== 0) || Boolean(run.signal);
    return {
      state: failed ? 'failed' : 'stopped',
      ports: [],
      processes: [],
      exitCode: run.exitCode,
      signal: run.signal
    };
  }
  const matched = projectActionProcessesFor(definition, processes);
  const ports = [...new Set(matched.map((process) => process.port).filter((port) => port > 0))].sort(
    (left, right) => left - right
  );
  return {
    state: ports.length > 0 ? 'running' : 'starting',
    ports,
    processes: matched,
    exitCode: null,
    signal: null
  };
}

function joinWords(words: string[]): string {
  if (words.length === 0) return '';
  if (words.length === 1) return words[0];
  return `${words.slice(0, -1).join(', ')} and ${words[words.length - 1]}`;
}

export function describeProjectActionState(status: {
  state: ProjectActionState;
  ports: number[];
  exitCode: number | null;
  signal: string | null;
}): string {
  if (status.state === 'running') {
    const ports = status.ports.map((port) => String(port));
    return `running on ${ports.length === 1 ? 'port' : 'ports'} ${joinWords(ports)}`;
  }
  if (status.state === 'starting') return 'started, no port yet';
  if (status.state === 'failed') {
    if (status.signal) return `stopped by ${status.signal}`;
    return `stopped with error code ${status.exitCode ?? 'unknown'}`;
  }
  return 'not running';
}

export function buildProjectActionRows(
  definitions: readonly ProjectActionDefinition[],
  runsByOwnedId: Record<string, ProjectActionRunRecord>,
  processes: readonly ProjectActionProcess[]
): ProjectActionRow[] {
  const runByStack = new Map<string, ProjectActionRunRecord>();
  for (const run of Object.values(runsByOwnedId)) runByStack.set(run.stackId, run);
  return definitions.map((definition) => {
    const run = runByStack.get(definition.id) ?? null;
    const status = deriveProjectActionState(definition, run, processes);
    return {
      ...status,
      definition,
      ownedId: run ? run.ownedId : null,
      statusLabel: describeProjectActionState(status)
    };
  });
}
