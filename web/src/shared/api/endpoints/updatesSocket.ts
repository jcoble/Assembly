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

export async function cancelMachineUpdates(options: { signal?: AbortSignal } = {}): Promise<{ started: boolean }> {
  return await socketClient.call('updates', 'cancel', {}, options);
}

export async function installMachineUpdate(
  machine: string,
  options: { signal?: AbortSignal } = {}
): Promise<{ started: boolean }> {
  return await socketClient.call('updates', 'install', { machine }, options);
}

export async function restartUpdatedProviders(options: { signal?: AbortSignal } = {}): Promise<{ started: boolean }> {
  return await socketClient.call('updates', 'restart', {}, options);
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
