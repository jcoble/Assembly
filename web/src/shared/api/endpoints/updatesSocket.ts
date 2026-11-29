import { socketClient } from '../socket/socketClient';

export interface InstalledToolsDto {
  adapters: Record<string, string>;
  packaging?: Record<string, unknown> | null;
  clis?: unknown[];
}

export async function fetchInstalledTools(options: { signal?: AbortSignal } = {}): Promise<InstalledToolsDto> {
  return await socketClient.call<InstalledToolsDto>('updates', 'installed', {}, options);
}

export async function startMachineUpdates(options: { signal?: AbortSignal } = {}): Promise<{ started: boolean }> {
  return await socketClient.call('updates', 'start', {}, options);
}

export async function cancelMachineUpdates(options: { signal?: AbortSignal } = {}): Promise<{ started: boolean }> {
  return await socketClient.call('updates', 'cancel', {}, options);
}

export async function installMachineUpdate(machine: string, options: { signal?: AbortSignal } = {}): Promise<{ started: boolean }> {
  return await socketClient.call('updates', 'install', { machine }, options);
}

export async function restartUpdatedProviders(options: { signal?: AbortSignal } = {}): Promise<{ started: boolean }> {
  return await socketClient.call('updates', 'restart', {}, options);
}

export async function notifyAppStarted(options: { signal?: AbortSignal } = {}): Promise<{ checked: boolean }> {
  return await socketClient.call('updates', 'appStarted', {}, options);
}

export async function checkMachineUpdates(machine: string, options: { signal?: AbortSignal } = {}): Promise<{ checked: boolean }> {
  return await socketClient.call('updates', 'check', { machine }, options);
}

export async function checkProviderCli(
  args: { machineId: string; providerId: string; accountContext: string; configurationTargetId: string },
  options: { signal?: AbortSignal } = {}
): Promise<Record<string, unknown>> {
  return await socketClient.call('updates', 'checkCli', args, options);
}
