import { socketClient } from '../socket/socketClient';

export interface InstalledCliDto {
  family: string;
  version?: string | null;
}

export interface InstalledToolsDto {
  adapters: Record<string, string>;
  packaging?: string | null;
  clis?: InstalledCliDto[];
}

export interface CliCandidateDto {
  version: string;
  package?: string | null;
}

export interface CliCheckResultDto {
  machineId: string;
  providerId: string;
  accountContext: string;
  configurationTargetId: string;
  installedVersion?: string | null;
  manager: string;
  source: string;
  candidate?: CliCandidateDto | null;
  comparison: string;
  reason?: string | null;
}

export interface CliUpdateArgsDto {
  machineId: string;
  providerId: string;
  accountContext: string;
  configurationTargetId: string;
}

export interface CliUpdateResultDto {
  machineId: string;
  providerId: string;
  accountContext: string;
  configurationTargetId: string;
  previousVersion?: string | null;
  installedVersion?: string | null;
  updated: boolean;
  message: string;
}

export async function fetchInstalledTools(options: { signal?: AbortSignal } = {}): Promise<InstalledToolsDto> {
  return await socketClient.call<InstalledToolsDto>('updates', 'installed', {}, options);
}

export async function startMachineUpdates(
  options: { machine?: string; signal?: AbortSignal } = {}
): Promise<{ started: boolean }> {
  const payload = options.machine ? { machine: options.machine } : {};
  return await socketClient.call('updates', 'start', payload, { signal: options.signal });
}

export async function cancelMachineUpdates(
  options: { machine?: string; signal?: AbortSignal } = {}
): Promise<{ started: boolean }> {
  const payload = options.machine ? { machine: options.machine } : {};
  return await socketClient.call('updates', 'cancel', payload, { signal: options.signal });
}

export async function installMachineUpdate(
  machine: string,
  options: { resetUnrecognized?: boolean; signal?: AbortSignal } = {}
): Promise<{ started: boolean }> {
  const payload = options.resetUnrecognized ? { machine, resetUnrecognized: true } : { machine };
  return await socketClient.call('updates', 'install', payload, { signal: options.signal });
}

export async function restartUpdatedProviders(
  options: { machine?: string; signal?: AbortSignal } = {}
): Promise<{ started: boolean }> {
  if (options.machine) {
    const reply = await applyUpdatesAll(
      { machine: options.machine, mode: 'now_if_idle' },
      { signal: options.signal }
    );
    return { started: reply.started };
  }
  return await socketClient.call('updates', 'restart', {}, { signal: options.signal });
}

export interface ApplyPreviewSessionDto {
  machine: string;
  sessionId: string;
  title: string;
  provider?: string | null;
  reason?: string | null;
}

export interface ApplyPreviewTerminalDto {
  machine: string;
  terminalId: string;
  title?: string | null;
  cwd?: string | null;
}

export interface ApplyPreviewMachineDto {
  machine: string;
  stagedVersion?: string | null;
  idle: boolean;
  activeSessionCount: number;
  openTerminalCount: number;
}

export interface ApplyPreviewReplyDto {
  targetVersion?: string | null;
  canApplyImmediately: boolean;
  activeAgentSessions: ApplyPreviewSessionDto[];
  openTerminals: ApplyPreviewTerminalDto[];
  idleStagedMachines: string[];
  busyStagedMachines: string[];
  machines?: ApplyPreviewMachineDto[];
}

export interface ApplyAllArgsDto {
  machine?: string;
  mode: 'now_if_idle' | 'wait_idle' | 'idle_only';
  allowCloseTerminals?: boolean;
}

export interface ApplyAllReplyDto {
  started: boolean;
  waitingIdle?: boolean;
  activeCount?: number;
  appliedMachines?: string[];
  deferredMachines?: string[];
  reason?: string | null;
}

export async function previewUpdatesApply(
  args: { machine?: string } = {},
  options: { signal?: AbortSignal } = {}
): Promise<ApplyPreviewReplyDto> {
  return await socketClient.call<ApplyPreviewReplyDto>('updates', 'applyPreview', args, options);
}

export async function applyUpdatesAll(
  args: ApplyAllArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<ApplyAllReplyDto> {
  return await socketClient.call<ApplyAllReplyDto>('updates', 'applyAll', { ...args }, options);
}

export async function cancelUpdatesApplyWait(
  args: { machine?: string } = {},
  options: { signal?: AbortSignal } = {}
): Promise<{ cancelled: boolean }> {
  return await socketClient.call<{ cancelled: boolean }>('updates', 'cancelApplyWait', args, options);
}

export async function notifyAppStarted(options: { signal?: AbortSignal } = {}): Promise<{ checked: boolean }> {
  return await socketClient.call('updates', 'appStarted', {}, options);
}

export async function checkMachineUpdates(
  machine: string,
  options: { signal?: AbortSignal } = {}
): Promise<{ checked: boolean }> {
  return await socketClient.call('updates', 'check', { machine }, options);
}

export async function checkProviderCli(
  args: { machineId: string; providerId: string; accountContext: string; configurationTargetId: string },
  options: { signal?: AbortSignal } = {}
): Promise<CliCheckResultDto> {
  return await socketClient.call<CliCheckResultDto>('updates', 'checkCli', args, options);
}

export async function checkLocalDesktopUpdate(
  options: { signal?: AbortSignal } = {}
): Promise<{ checked: boolean }> {
  return await socketClient.call<{ checked: boolean }>('updates', 'checkLocal', {}, options);
}

export async function runProviderCliUpdate(
  args: CliUpdateArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<CliUpdateResultDto> {
  return await socketClient.call<CliUpdateResultDto>('updates', 'updateCli', { ...args }, options);
}
