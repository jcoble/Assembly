import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export interface ProviderChallengeDto {
  operationId: string;
  generation: number;
  link?: string | null;
  callbackHost?: string | null;
  callbackPort?: number | null;
  wantsCode?: boolean;
  terminalId?: string | null;
  ready?: boolean;
}

export interface ProviderRuntimeSettingsDto {
  binaryPath?: string | null;
  configHome?: string | null;
  shadowHome?: string | null;
  launchArguments?: string[];
}

export interface ProviderRuntimeDto {
  machine: string;
  provider: string;
  revision: number;
  configurationTargetId?: string | null;
  accountContext?: string | null;
  settings: ProviderRuntimeSettingsDto;
}

/** Subscribes to the .NET `provider_runtime` topic for a machine. */
export function subscribeProviderRuntime(
  machine: string,
  listener: (event: TopicEvent<{ machine: string; revision: number }>) => void
): () => void {
  return socketClient.subscribe('provider_runtime', listener, { key: machine });
}

export async function fetchProviderChallenge(
  args: { operationId: string; machine?: string },
  options: { signal?: AbortSignal } = {}
): Promise<ProviderChallengeDto> {
  return await socketClient.call<ProviderChallengeDto>('providers', 'challenge', args, options);
}

export async function submitProviderCode(
  args: { operationId: string; expectedGeneration: number; code: string; machine?: string },
  options: { signal?: AbortSignal } = {}
): Promise<void> {
  await socketClient.call('providers', 'submitCode', args, options);
}

export async function acknowledgeProviderUrl(
  args: { operationId: string; expectedGeneration: number; originalUrl: string; machine?: string },
  options: { signal?: AbortSignal } = {}
): Promise<void> {
  await socketClient.call('providers', 'acknowledgeUrl', args, options);
}

export async function readProviderRuntime(
  args: { machine: string; provider: string },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<ProviderRuntimeDto> {
  return await socketClient.call<ProviderRuntimeDto>('providers', 'runtimeRead', args, options);
}

export async function saveProviderRuntime(
  args: { machine: string; provider: string; expectedRevision: number; settings: ProviderRuntimeSettingsDto },
  options: { signal?: AbortSignal } = {}
): Promise<ProviderRuntimeDto> {
  return await socketClient.call<ProviderRuntimeDto>('providers', 'runtimeSave', args, options);
}
