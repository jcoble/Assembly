import { socketClient } from '../socket/socketClient';
import type { ExpectedSourceDto } from './gitDto';

export interface RuntimeContextProjectDto {
  id: string;
  name: string;
  path: string;
}

export interface RuntimeContextDto {
  pid: number;
  command: string;
  port: number;
  cwd: string;
  projectID?: string | null;
  projectName: string;
  rootLabel: string;
}

export interface ProcessKillResultDto {
  ok: boolean;
  message: string;
}

export interface CreateRunSessionArgsDto {
  stackId?: string | null;
  cwd: string;
  script?: string | null;
  title?: string | null;
  machine?: string | null;
  session?: string | null;
  projectId?: string | null;
  expectedSource?: ExpectedSourceDto | null;
}

export interface CreateRunSessionResultDto {
  sessionId: string;
  machine?: string | null;
  folder: string;
  title: string;
  stackId?: string | null;
}

/** Lists listening TCP processes matched against project folders on local or remote hosts. */
export async function listRuntimeContexts(
  args: {
    projects: readonly RuntimeContextProjectDto[];
    machine?: string | null;
    session?: string | null;
    expectedSource?: ExpectedSourceDto | null;
  },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<RuntimeContextDto[]> {
  return await socketClient.call<RuntimeContextDto[]>(
    'processes',
    'listRuntimeContexts',
    {
      projects: args.projects,
      ...(args.machine ? { machine: args.machine } : {}),
      ...(args.session ? { session: args.session } : {}),
      ...(args.expectedSource ? { expectedSource: args.expectedSource } : {})
    },
    options
  );
}

/** Safely asks one verified workspace/listening process to stop by exact PID. */
export async function killProcess(
  args: {
    pid: number;
    expectedCommand?: string | null;
    machine?: string | null;
    session?: string | null;
    expectedSource?: ExpectedSourceDto | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<ProcessKillResultDto> {
  return await socketClient.call<ProcessKillResultDto>(
    'processes',
    'kill',
    {
      pid: args.pid,
      ...(args.expectedCommand ? { expectedCommand: args.expectedCommand } : {}),
      ...(args.machine ? { machine: args.machine } : {}),
      ...(args.session ? { session: args.session } : {}),
      ...(args.expectedSource ? { expectedSource: args.expectedSource } : {})
    },
    options
  );
}

/** Creates a standalone non-agent Run session in the Engine and session rail. */
export async function createRunSessionRpc(
  args: CreateRunSessionArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<CreateRunSessionResultDto> {
  return await socketClient.call<CreateRunSessionResultDto>(
    'sessions',
    'createRunSession',
    {
      cwd: args.cwd,
      ...(args.stackId ? { stackId: args.stackId } : {}),
      ...(args.script ? { script: args.script } : {}),
      ...(args.title ? { title: args.title } : {}),
      ...(args.machine ? { machine: args.machine } : {}),
      ...(args.session ? { session: args.session } : {}),
      ...(args.projectId ? { projectId: args.projectId } : {}),
      ...(args.expectedSource ? { expectedSource: args.expectedSource } : {})
    },
    options
  );
}
