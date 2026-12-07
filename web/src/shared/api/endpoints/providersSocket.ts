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
  message?: string | null;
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

export interface ProviderCatalogRecipeDto {
  id: string;
  name: string;
  icon?: string | null;
  hasExternalAdapter?: boolean;
  adapterKind?: 'node_bundle_acp' | 'builtin_cli' | string;
  adapterName?: string | null;
  cliBinaryName?: string | null;
  homebrewCask?: string | null;
  supportsHomebrew?: boolean | null;
  supportsProxy?: boolean;
  estimatedDownloadMb?: number | null;
  installSummary?: string | null;
  keptConfigNote?: string | null;
  launchArgs?: string[] | null;
  sortOrder?: number | null;
}

export interface ProviderPolicyDto {
  provider: string;
  provisioned: boolean;
  enabled?: boolean;
  autoSyncRemotes?: boolean;
  machineHolds?: string[];
  pausedMachines?: string[];
}

export interface ProviderDetectionDto {
  machine: string;
  provider: string;
  cliStatus: 'installed' | 'missing' | 'outdated' | string;
  cliVersion?: string | null;
  latestVersion?: string | null;
  cliPath?: string | null;
  manager?: string | null;
  cliInstalledByAssembly?: boolean | null;
  adapterStatus: 'installed' | 'missing' | 'outdated' | 'builtin' | string;
  adapterVersion?: string | null;
  latestAdapterVersion?: string | null;
  nodeStatus?: 'available' | 'missing' | 'outdated' | string | null;
  estimatedDownloadMb?: number | null;
  customPathMissing?: boolean | null;
  pausedSync?: boolean | null;
  regionBlocked?: boolean | null;
  authHint?: boolean | null;
  healthCode?: string | null;
  detail?: string | null;
}

export interface ProviderCatalogDto {
  localOs?: string;
  localMachineLabel: string;
  provisioned?: string[];
  disabled?: string[];
  machineHolds?: Record<string, string[]>;
  autoUpdateTools?: boolean;
  autoDownloadUpdates?: boolean;
  recipes: ProviderCatalogRecipeDto[];
  policies: ProviderPolicyDto[];
  detections?: ProviderDetectionDto[];
  detectionsByMachine?: Record<string, ProviderDetectionDto[]>;
}

export type ProviderOpComponent =
  | 'all'
  | 'cli'
  | 'adapter'
  | 'node_runtime'
  | 'remote_host'
  | 'missing'
  | string;

export type ProviderOpKind =
  | 'install'
  | 'reinstall'
  | 'update'
  | 'uninstall'
  | 'sync'
  | 'uninstall_host'
  | string;

export type ProviderOpState =
  | 'queued'
  | 'running'
  | 'verifying'
  | 'completed'
  | 'failed'
  | 'cancelled'
  | 'blocked'
  | string;

export interface ProviderProvisionOpDto {
  opId: string;
  machine: string;
  provider: string;
  component: ProviderOpComponent;
  kind: ProviderOpKind;
  state: ProviderOpState;
  phase: string;
  stepIndex: number;
  stepCount: number;
  stepText: string;
  percent: number | null;
  bytesDownloaded?: number | null;
  bytesTotal?: number | null;
  cancellable: boolean;
  errorCode?: string | null;
  errorDetail?: string | null;
  recoveryAction?: string | null;
  prereqCommand?: string | null;
  updatedMs: number;
}

export interface ActiveSessionBlockRefDto {
  sessionId: string;
  title: string;
  machine?: string | null;
  provider?: string | null;
  kind: 'turn' | 'workflow' | 'sign_in' | 'terminal' | 'helper' | string;
  detail?: string | null;
}

export interface UninstallMachineImpactDto {
  machine: string;
  label?: string | null;
  connected?: boolean;
  cliInstalled?: boolean;
  adapterInstalled?: boolean;
  cliInstalledByAssembly?: boolean;
  cliManager?: string | null;
  cliPath?: string | null;
  hasSharedBundle?: boolean;
}

export interface UninstallInspectionDto {
  canProceedSafely: boolean;
  blockingSessions: ActiveSessionBlockRefDto[];
  openTerminalsCount?: number;
  affectedMachines: UninstallMachineImpactDto[];
  offlineMachines?: string[];
  preservedPaths: string[];
  optionalWipePaths: string[];
  cliInstalledByAssembly?: boolean;
  cliManager?: string | null;
  cliPath?: string | null;
  hasExternalAdapter?: boolean;
  keptConfigNote?: string | null;
  shellCommandName?: string | null;
  sshUnreachable?: boolean;
  errorDetail?: string | null;
}

/** Subscribes to the .NET `provider_ops` topic for live install/update/uninstall progress. */
export function subscribeProviderOps(
  listener: (event: TopicEvent<ProviderProvisionOpDto | null>) => void,
  machine?: string
): () => void {
  return socketClient.subscribe<ProviderProvisionOpDto | null>(
    'provider_ops',
    listener,
    machine ? { key: machine } : {}
  );
}

export async function fetchProviderCatalog(
  options: { signal?: AbortSignal } = {}
): Promise<ProviderCatalogDto> {
  return await socketClient.call<ProviderCatalogDto>('providers', 'catalog', {}, options);
}

export async function detectProvidersNow(
  args: { machine?: string; provider?: string } = {},
  options: { signal?: AbortSignal } = {}
): Promise<{ machine?: string; snapshot?: ProviderDetectionDto[]; detections?: ProviderDetectionDto[] }> {
  return await socketClient.call('providers', 'detectNow', args, options);
}

export async function provisionProvider(
  args: { provider: string; provisioned: boolean; updateOutdated?: boolean; machines?: string[] },
  options: { signal?: AbortSignal } = {}
): Promise<{ policy?: ProviderPolicyDto; operations?: ProviderProvisionOpDto[] }> {
  return await socketClient.call('providers', 'provision', args, options);
}

export async function installProvider(
  args: {
    machine: string;
    provider: string;
    component?: 'all' | 'cli' | 'adapter' | 'missing';
    channel?: string;
    forceRepair?: boolean;
    updateOutdated?: boolean;
    resetCustomPath?: boolean;
  },
  options: { signal?: AbortSignal } = {}
): Promise<{ opId: string; started: boolean; operation?: ProviderProvisionOpDto | null; reason?: string | null }> {
  return await socketClient.call('providers', 'install', args, options);
}

export async function updateProviderComponent(
  args: { machine: string; provider: string; component: 'cli' | 'adapter' | 'all' },
  options: { signal?: AbortSignal } = {}
): Promise<{ opId: string; started: boolean; deferred?: boolean | null; deferReason?: string | null; reason?: string | null }> {
  return await socketClient.call('providers', 'updateComponent', args, options);
}

export async function cancelProviderOp(
  args: { opId: string; machine?: string },
  options: { signal?: AbortSignal } = {}
): Promise<{ cancelled: boolean }> {
  return await socketClient.call('providers', 'cancelOp', args, options);
}

export async function inspectProviderUninstall(
  args: {
    scope: 'component' | 'provider_machine' | 'provider_all' | 'remote_host';
    machine?: string;
    provider?: string;
    component?: 'cli' | 'adapter';
  },
  options: { signal?: AbortSignal } = {}
): Promise<UninstallInspectionDto> {
  return await socketClient.call<UninstallInspectionDto>('providers', 'inspectUninstall', args, options);
}

export async function uninstallProvider(
  args: {
    scope: 'component' | 'provider_machine' | 'provider_all';
    machine?: string;
    provider: string;
    component?: 'cli' | 'adapter';
    removePreexistingCli?: boolean;
    wipeConfigAndAuth?: boolean;
    stopActiveSessions?: boolean;
  },
  options: { signal?: AbortSignal } = {}
): Promise<{
  operations?: ProviderProvisionOpDto[];
  offlineMachinesMarkedDisabled?: string[];
  uninstalled?: boolean;
}> {
  return await socketClient.call('providers', 'uninstall', args, options);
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

export async function signOutProvider(
  args: { targetId: string; machine?: string },
  options: { signal?: AbortSignal } = {}
): Promise<{ signedOut: boolean }> {
  return await socketClient.call<{ signedOut: boolean }>('providers', 'signOut', args, options);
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
