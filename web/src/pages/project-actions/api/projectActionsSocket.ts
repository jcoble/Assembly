import {
  backendGap,
  closeTerminal,
  decodeTerminalBytes,
  fetchTerminals,
  listFiles,
  readTerminal,
  readWorkspaceSnapshot,
  startTerminal,
  subscribeTerminalOutput,
  type FileListingDto,
  type TerminalInfoDto,
  type TerminalOutputDto,
  type TerminalReadDto,
  type TopicEvent,
  type WorkspaceReadDto
} from '@/shared/api';
import type { ProjectActionProcess } from '../model/projectActionDefinitions';

export interface ProjectScanTarget {
  id: string;
  name: string;
  path: string;
}

export interface RunSessionStartRequest {
  stackId: string;
  cwd: string;
  script: string;
  title: string;
}

export interface ProcessKillOutcome {
  ok: boolean;
  message: string;
}

/** Starts an owner-less local command terminal over `.NET` `/socket/terminal`. */
export async function startProjectActionTerminal(
  cwd: string,
  command: string,
  options: { signal?: AbortSignal } = {}
): Promise<TerminalInfoDto> {
  return await startTerminal({ cwd, command }, options);
}

/** Stops an active project action command terminal over `.NET` `/socket/terminal`. */
export async function stopProjectActionTerminal(terminalId: string): Promise<void> {
  await closeTerminal(terminalId);
}

/** Lists active terminals so surviving project action runs can be reconciled on open/refresh. */
export async function listProjectActionTerminals(
  options: { signal?: AbortSignal } = {}
): Promise<TerminalInfoDto[]> {
  return await fetchTerminals(undefined, options);
}

/** Reads a page (`<= 1 MiB`) of a command terminal's output ring. */
export async function readProjectActionTerminalOutput(
  terminalId: string,
  offset: number,
  options: { signal?: AbortSignal } = {}
): Promise<TerminalReadDto> {
  return await readTerminal(terminalId, offset, options);
}

/** Subscribes to live output and exit events for one command terminal. */
export function subscribeProjectActionOutput(
  terminalId: string,
  listener: (event: TopicEvent<TerminalOutputDto>) => void
): () => void {
  return subscribeTerminalOutput(terminalId, listener);
}

/** Decodes base64 PTY output bytes from `.NET` `/socket/terminal`. */
export { decodeTerminalBytes };

/** Reads workspace snapshot metadata when inspecting a session workspace. */
export async function readProjectActionWorkspace(
  args: { machine: string; sessionId: string; checkoutRoot: string },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<WorkspaceReadDto> {
  return await readWorkspaceSnapshot(args, options);
}

/** Reads project root entries through `.NET` `files/list`. */
export async function listProjectActionFolder(
  session: string,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<FileListingDto> {
  return await listFiles({ session, dir: '' }, options);
}

/**
 * Listening-port / runtime-context scan per project folder.
 * Typed backend gap until `.NET` exposes listening-port discovery.
 */
export async function fetchListeningProcesses(
  _projects: readonly ProjectScanTarget[]
): Promise<ProjectActionProcess[]> {
  return backendGap(
    'processes',
    'listRuntimeContexts',
    'mac-command-bar/tauri-svelte-preview/src/lib/shell/stacks/stackService.ts:list_runtime_contexts'
  );
}

/**
 * Stop an external listening process by PID (`processBackend.ts:kill_process`).
 * Typed backend gap until `.NET` exposes process kill RPC.
 */
export async function killListeningProcess(
  _pid: number,
  _expectedCommand?: string
): Promise<ProcessKillOutcome> {
  return backendGap(
    'processes',
    'kill',
    'mac-command-bar/tauri-svelte-preview/src/lib/shell/processes/processBackend.ts:kill_process'
  );
}

/**
 * Create a standalone non-agent run session in the session rail.
 * Typed backend gap until `.NET` `sessions/create` supports terminal-only run sessions.
 */
export async function createRunSession(_request: RunSessionStartRequest): Promise<string> {
  return backendGap(
    'sessions',
    'createRunSession',
    'mac-command-bar/tauri-svelte-preview/src/lib/shell/stacks/stackService.ts:onStartStack'
  );
}
