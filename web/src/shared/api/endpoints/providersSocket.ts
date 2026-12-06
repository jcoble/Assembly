import { socketClient } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';
import type { OpenAiCompatibleConfigDto } from './machinesSocket';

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
  revision: string;
  configurationTargetId?: string | null;
  accountContext?: string | null;
  settings: ProviderRuntimeSettingsDto;
  name?: string | null;
  origin?: string | null;
  command?: string | null;
  args?: string[] | null;
  env?: Record<string, string> | null;
  isApiKey?: boolean | null;
  hasKey?: boolean | null;
  acpVersion?: number | null;
  api?: OpenAiCompatibleConfigDto | null;
}

export interface ProviderProbeArgsDto {
  machine: string;
  command: string;
  args?: string[];
  env?: Record<string, string>;
}

export interface ProviderProbeReplyDto {
  ok: boolean;
  protocolVersion?: number | null;
  adapterName?: string | null;
  adapterVersion?: string | null;
  models?: string[] | null;
  authMethods?: string[] | null;
  authRequired?: boolean;
  error?: string | null;
}

export interface ProviderAddArgsDto {
  machine: string;
  id: string;
  name: string;
  origin: 'custom' | 'openai';
  command?: string | null;
  args?: string[] | null;
  env?: Record<string, string> | null;
  cli?: string | null;
  protocolVersion?: number | null;
  api?: OpenAiCompatibleConfigDto | null;
  apiKey?: string | null;
}

export interface ProviderUpdateArgsDto {
  machine: string;
  provider: string;
  expectedRevision: string;
  name?: string | null;
  command?: string | null;
  args?: string[] | null;
  env?: Record<string, string> | null;
  cli?: string | null;
  protocolVersion?: number | null;
  api?: OpenAiCompatibleConfigDto | null;
  apiKey?: string | null;
  clearKey?: boolean;
}

export interface ProviderRemoveReplyDto {
  machine: string;
  provider: string;
  revision: string;
  removed: boolean;
}

export interface ProviderSetKeyReplyDto {
  machine: string;
  provider: string;
  revision: string;
  hasKey: boolean;
}

export interface ProviderDiscoverModelsReplyDto {
  models: string[];
  normalizedBaseUrl: string;
}

export type ProviderProxyMode = 'off' | 'auto' | 'ssh' | 'tailscale';

export type ProviderProxyTransport = 'none' | 'tailscale' | 'ssh';

export interface ProviderProxyStatusDto {
  machine: string;
  provider: string;
  mode: ProviderProxyMode;
  activeTransport: ProviderProxyTransport;
  active: boolean;
  isRemote: boolean;
  tailscaleInstalled: boolean;
  tailscaleRunning: boolean;
  tailscaleIp?: string | null;
  tailscaleExitNode?: string | null;
  lastError?: string | null;
  lastErrorCode?: string | null;
}

/** Subscribes to the .NET `provider_runtime` topic for a machine. */
export function subscribeProviderRuntime(
  machine: string,
  listener: (event: TopicEvent<{ machine: string; revision: string }>) => void
): () => void {
  return socketClient.subscribe('provider_runtime', listener, { key: machine });
}

export async function fetchProviderChallenge(
  args: { operationId: string; machine?: string },
  options: { signal?: AbortSignal } = {}
): Promise<ProviderChallengeDto | null> {
  return await socketClient.call<ProviderChallengeDto | null>('providers', 'challenge', args, options);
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
  args: { machine: string; provider: string; expectedRevision: string; settings: ProviderRuntimeSettingsDto },
  options: { signal?: AbortSignal } = {}
): Promise<ProviderRuntimeDto> {
  return await socketClient.call<ProviderRuntimeDto>('providers', 'runtimeSave', args, options);
}

export async function readProviderProxyStatus(
  args: { machine: string; provider: string },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<ProviderProxyStatusDto> {
  return await socketClient.call<ProviderProxyStatusDto>('providers', 'proxyStatus', args, options);
}

export async function saveProviderProxyMode(
  args: { machine: string; provider: string; mode: ProviderProxyMode },
  options: { signal?: AbortSignal } = {}
): Promise<ProviderProxyStatusDto> {
  return await socketClient.call<ProviderProxyStatusDto>('providers', 'proxySave', args, options);
}

export async function probeCustomProvider(
  args: ProviderProbeArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<ProviderProbeReplyDto> {
  return await socketClient.call<ProviderProbeReplyDto>('providers', 'probe', { ...args }, options);
}

export async function addCustomProvider(
  args: ProviderAddArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<ProviderRuntimeDto> {
  return await socketClient.call<ProviderRuntimeDto>('providers', 'add', { ...args }, options);
}

export async function updateCustomProvider(
  args: ProviderUpdateArgsDto,
  options: { signal?: AbortSignal } = {}
): Promise<ProviderRuntimeDto> {
  return await socketClient.call<ProviderRuntimeDto>('providers', 'update', { ...args }, options);
}

export async function removeCustomProvider(
  args: { machine: string; provider: string; expectedRevision: string },
  options: { signal?: AbortSignal } = {}
): Promise<ProviderRemoveReplyDto> {
  return await socketClient.call<ProviderRemoveReplyDto>('providers', 'remove', args, options);
}

export async function setProviderApiKey(
  args: { machine: string; provider: string; key?: string | null },
  options: { signal?: AbortSignal } = {}
): Promise<ProviderSetKeyReplyDto> {
  return await socketClient.call<ProviderSetKeyReplyDto>('providers', 'setKey', args, options);
}

export async function discoverProviderModels(
  args: { machine: string; baseUrl: string; apiKey?: string | null; existingProvider?: string | null },
  options: { signal?: AbortSignal } = {}
): Promise<ProviderDiscoverModelsReplyDto> {
  return await socketClient.call<ProviderDiscoverModelsReplyDto>(
    'providers',
    'discoverModels',
    args,
    options
  );
}
