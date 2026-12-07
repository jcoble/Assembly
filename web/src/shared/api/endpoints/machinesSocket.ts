import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export interface UpdateItemDto {
  kind: 'desktop' | 'backend' | 'adapter' | 'cli' | string;
  name: string;
  current?: string | null;
  wanted?: string | null;
  state: 'behind' | 'unknown' | 'current' | 'newer' | string;
  stageState?:
    | 'none'
    | 'downloading'
    | 'staged'
    | 'waiting_idle'
    | 'applying'
    | 'failed'
    | 'external_managed'
    | string
    | null;
  stagedVersion?: string | null;
  deferReason?: string | null;
  activeCount?: number | null;
  managedBy?: 'assembly' | 'npm' | 'pnpm' | 'self' | 'homebrew' | 'standalone' | 'native' | 'custom' | 'unknown' | string | null;
  bytesDownloaded?: number | null;
  bytesTotal?: number | null;
}

export interface AutoToolsStatusDto {
  running: boolean;
  deferredCount: number;
  currentLabel?: string | null;
  summary?: string | null;
  error?: string | null;
}

export interface RemoteBackendDto {
  commit?: string | null;
  localCommit?: string | null;
  differs?: boolean;
  version?: string | null;
  localVersion?: string | null;
}

export interface MachineDto {
  name: string;
  kind?: string | null;
  engine?: string | null;
  status?: string | null;
  connected?: boolean;
  reachable?: boolean;
  local?: boolean;
  reason?: string | null;
  reasonCode?: string | null;
  checked?: boolean;
  ssh?: string | null;
  port?: number | null;
  tokenFile?: string | null;
  version?: string | null;
  backend?: RemoteBackendDto | null;
  updates?: UpdateItemDto[];
  updating?: boolean;
  updateNote?: string | null;
  updateErrorReason?: string | null;
  quit?: boolean;
  offlineSinceMs?: number | null;
  restartReady?: string | null;
  restarting?: boolean;
  restartNote?: string | null;
  cantUpdate?: string | null;
  updatePercent?: number | null;
  updateCancellable?: boolean;
  autoToolsStatus?: AutoToolsStatusDto | null;
  applyWaitingIdle?: boolean | null;
  applyWaitingCount?: number | null;
  localActiveRuns?: number | null;
  localOpenTerminals?: number | null;
  bytesDownloaded?: number | null;
  bytesTotal?: number | null;
}

export interface OpenAiCompatibleConfigDto {
  baseUrl: string;
  models: string[];
  defaultModel?: string | null;
  preset?: string | null;
  requiresKey?: boolean;
}

export interface MachineAgentDto {
  id: string;
  name: string;
  targetId?: string | null;
  accountContext?: string | null;
  providerTargetId?: string | null;
  icon?: string | null;
  origin?: string | null;
  isApiKey?: boolean | null;
  hasKey?: boolean | null;
  acpVersion?: number | null;
  api?: OpenAiCompatibleConfigDto | null;
}

/** Subscribes to the .NET `machines` topic. */
export function subscribeMachines(
  listener: (event: TopicEvent<MachineDto | null>) => void
): () => void {
  return socketClient.subscribe<MachineDto | null>('machines', listener);
}

export async function connectMachine(machine: string, options: { signal?: AbortSignal } = {}): Promise<MachineDto> {
  return await socketClient.call<MachineDto>('machines', 'connect', { machine }, options);
}

export async function disconnectMachine(name: string, options: { signal?: AbortSignal } = {}): Promise<MachineDto> {
  return await socketClient.call<MachineDto>('machines', 'disconnect', { name }, options);
}

export async function saveMachine(
  args: { name: string; ssh: string; port?: number; tokenFile?: string },
  options: { signal?: AbortSignal } = {}
): Promise<MachineDto> {
  return await socketClient.call<MachineDto>('machines', 'set', args, options);
}

export async function removeMachine(name: string, options: { signal?: AbortSignal } = {}): Promise<{ ok?: boolean }> {
  return await socketClient.call<{ ok?: boolean }>('machines', 'remove', { name }, options);
}

export interface UninstallRemoteArgsDto {
  name: string;
  deleteRemoteData: boolean;
  purgeLocalCache: boolean;
  stopActiveSessions?: boolean;
}

export interface UninstallRemoteReplyDto {
  uninstalled: boolean;
  retiredMachineId?: string | null;
  preservedHistoryCount?: number;
  sshUnreachable?: boolean;
  errorCode?: string | null;
  errorDetail?: string | null;
}

interface RemoteOpStartedDto {
  opId: string;
}

interface UninstallRemoteStatusDto {
  opId: string;
  done: boolean;
  result?: UninstallRemoteReplyDto | null;
}

export async function uninstallRemoteMachine(
  args: UninstallRemoteArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<UninstallRemoteReplyDto> {
  const started = await socketClient.call<RemoteOpStartedDto>(
    'machines',
    'startUninstallRemote',
    { ...args },
    options
  );
  while (true) {
    if (options.signal?.aborted) {
      throw new DOMException('Aborted', 'AbortError');
    }
    const status = await socketClient.call<UninstallRemoteStatusDto>(
      'machines',
      'waitUninstallRemote',
      { opId: started.opId, waitMs: 20_000 },
      options
    );
    if (status.done && status.result) {
      return status.result;
    }
  }
}

/** Lists available ACP agents on a machine via .NET `machines/agents`. */
export async function fetchMachineAgents(
  machine = '',
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<{ agents: MachineAgentDto[] }> {
  return await socketClient.call<{ agents: MachineAgentDto[] }>('machines', 'agents', { machine }, options);
}

export interface SshHostDto {
  host: string;
  hostName?: string | null;
}

export interface SshTargetDto {
  host: string;
  user: string;
  hostName: string;
  port: number;
}

/** Lists known SSH aliases and known_hosts entries from ~/.ssh via .NET `sshHosts/list`. */
export async function fetchSshHosts(
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<{ hosts: SshHostDto[] }> {
  return await socketClient.call<{ hosts: SshHostDto[] }>('sshHosts', 'list', {}, options);
}

/** Resolves effective user, hostName, and port for an SSH host via .NET `sshHosts/target` (`ssh -G`). */
export async function resolveSshTarget(
  host: string,
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<SshTargetDto> {
  return await socketClient.call<SshTargetDto>('sshHosts', 'target', { host }, options);
}
