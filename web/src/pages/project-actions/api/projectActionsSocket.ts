import {
  invalidateExpectedSourceIfStale,
  resolveExpectedSourceForProject
} from '@/entities/git-repository';
import {
  closeTerminal,
  createRunSessionRpc,
  decodeTerminalBytes,
  fetchTerminals,
  killProcess,
  listFiles,
  listRuntimeContexts,
  readTerminal,
  readWorkspaceSnapshot,
  startTerminal,
  subscribeTerminalOutput,
  type CreateRunSessionResultDto,
  type ExpectedSourceDto,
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
  machine?: string | null;
  session?: string | null;
  projectId?: string | null;
}

export type RunSessionCreated = CreateRunSessionResultDto;

export interface ProcessKillOutcome {
  ok: boolean;
  message: string;
}

/**
 * Starts a command terminal over `.NET` `/socket/terminal`.
 * When `owner` is a standalone Run session id, `RoutedTerminals` runs it on that session's machine
 * (local or remote `workbox-test`) inside the session's folder.
 */
export async function startProjectActionTerminal(
  cwd: string,
  command: string,
  options: { owner?: string | null; signal?: AbortSignal } = {}
): Promise<TerminalInfoDto> {
  const args = options.owner
    ? { owner: options.owner, command }
    : { cwd, command };
  return await startTerminal(args, { signal: options.signal });
}

/** Stops an active project action command terminal over `.NET` `/socket/terminal`. */
export async function stopProjectActionTerminal(terminalId: string): Promise<void> {
  await closeTerminal(terminalId);
}

/** Lists active terminals so surviving project action runs can be reconciled on open/refresh. */
export async function listProjectActionTerminals(
  options: { owner?: string; signal?: AbortSignal } = {}
): Promise<TerminalInfoDto[]> {
  return await fetchTerminals(options.owner, { signal: options.signal });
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

async function resolveRemoteExpectedSource(
  machine: string | null | undefined,
  signal?: AbortSignal
): Promise<ExpectedSourceDto | null> {
  const trimmed = machine?.trim();
  if (!trimmed || trimmed === 'local') return null;
  return await resolveExpectedSourceForProject(trimmed, signal);
}

/** Listening-port / runtime-context scan per project folder over `.NET` `processes/listRuntimeContexts`. */
export async function fetchListeningProcesses(
  projects: readonly ProjectScanTarget[],
  options: { machine?: string | null; session?: string | null; signal?: AbortSignal; key?: string } = {}
): Promise<ProjectActionProcess[]> {
  const machine = options.machine ?? null;
  const expectedSource = await resolveRemoteExpectedSource(machine, options.signal);
  try {
    const contexts = await listRuntimeContexts(
      { projects, machine, session: options.session ?? null, expectedSource },
      { signal: options.signal, key: options.key }
    );
    return contexts.map((context) => ({
      pid: context.pid,
      port: context.port,
      command: context.command,
      cwd: context.cwd,
      machine
    }));
  } catch (err) {
    invalidateExpectedSourceIfStale(err, machine);
    throw err;
  }
}

/** Stops one verified listening/workspace process by exact PID over `.NET` `processes/kill`. */
export async function killListeningProcess(
  pid: number,
  expectedCommand?: string,
  options: { machine?: string | null; session?: string | null; signal?: AbortSignal } = {}
): Promise<ProcessKillOutcome> {
  const machine = options.machine ?? null;
  const expectedSource = await resolveRemoteExpectedSource(machine, options.signal);
  try {
    return await killProcess(
      {
        pid,
        expectedCommand: expectedCommand ?? null,
        machine,
        session: options.session ?? null,
        expectedSource
      },
      { signal: options.signal }
    );
  } catch (err) {
    invalidateExpectedSourceIfStale(err, machine);
    throw err;
  }
}

/** Creates a standalone non-agent Run session in the Engine and session rail via `.NET` `sessions/createRunSession`. */
export async function createRunSession(
  request: RunSessionStartRequest,
  options: { signal?: AbortSignal } = {}
): Promise<RunSessionCreated> {
  const expectedSource = await resolveRemoteExpectedSource(request.machine, options.signal);
  try {
    return await createRunSessionRpc({ ...request, expectedSource }, options);
  } catch (err) {
    invalidateExpectedSourceIfStale(err, request.machine);
    throw err;
  }
}
