/**
 * Pure runtime form & binary-path reset helpers for `ProviderRuntimeSection`.
 * Zero Svelte runes and zero `@/` runtime imports so Node unit tests exercise directly.
 */

import type { ProviderRuntimeDto, ProviderRuntimeSettingsDto } from '@/shared/api';

export interface RuntimeSavePayload {
  machine: string;
  provider: string;
  expectedRevision: string;
  settings: ProviderRuntimeSettingsDto;
}

export interface ProviderRuntimeTransport {
  saveProviderRuntime: (
    args: RuntimeSavePayload,
    options?: { signal?: AbortSignal }
  ) => Promise<ProviderRuntimeDto>;
  detectNow?: (
    machine: string,
    provider?: string,
    options?: { signal?: AbortSignal }
  ) => Promise<unknown>;
  refreshAgents?: (machine: string) => Promise<unknown>;
}

export type ResetBinaryPathResult =
  | { ok: true; note: string; runtime?: ProviderRuntimeDto }
  | { ok: false; error: string };

export function shouldShowRuntimeResetButton(args: {
  customPathMissing: boolean;
  originalBinary: string;
}): boolean {
  return args.customPathMissing || args.originalBinary.trim().length > 0;
}

export function buildRuntimeSaveArgs(args: {
  machine: string;
  provider: string;
  runtime: ProviderRuntimeDto;
  binaryPath: string;
  configHome: string;
  overrideBinaryPath?: string | null;
}): { payload: RuntimeSavePayload; isBinaryReset: boolean } {
  const nextBinary =
    args.overrideBinaryPath !== undefined
      ? args.overrideBinaryPath
      : args.binaryPath.trim() || null;
  const nextHome = args.configHome.trim() || null;
  const hadOriginalBinary = Boolean((args.runtime.settings.binaryPath ?? '').trim());
  const isBinaryReset = nextBinary === null && (hadOriginalBinary || args.overrideBinaryPath === null);

  return {
    payload: {
      machine: args.machine,
      provider: args.provider,
      expectedRevision: args.runtime.revision,
      settings: {
        binaryPath: nextBinary,
        configHome: nextHome,
        shadowHome: args.runtime.settings.shadowHome ?? null,
        launchArguments: [...(args.runtime.settings.launchArguments ?? [])]
      }
    },
    isBinaryReset
  };
}

export async function resetProviderBinaryPath(
  args: {
    machine: string;
    detectMachine: string;
    provider: string;
    runtime: ProviderRuntimeDto | null;
    configHome: string;
    customPathMissing: boolean;
    onResetCustomPath?: () => Promise<{ ok: boolean; error?: string } | void> | void;
  },
  transport: ProviderRuntimeTransport,
  signal?: AbortSignal
): Promise<ResetBinaryPathResult> {
  if (args.customPathMissing && args.onResetCustomPath) {
    const outcome = await args.onResetCustomPath();
    if (outcome && outcome.ok === false) {
      return {
        ok: false,
        error: outcome.error || 'Could not reset custom binary path.'
      };
    }
    return { ok: true, note: 'Resetting to auto-detect…' };
  }

  if (!args.runtime) {
    return { ok: false, error: 'Runtime settings are still loading.' };
  }

  const { payload } = buildRuntimeSaveArgs({
    machine: args.machine,
    provider: args.provider,
    runtime: args.runtime,
    binaryPath: '',
    configHome: args.configHome,
    overrideBinaryPath: null
  });

  const saved = await transport.saveProviderRuntime(payload, { signal });
  if (signal?.aborted) {
    return { ok: true, runtime: saved, note: 'Reset to auto-detect' };
  }
  try {
    await Promise.all([
      transport.detectNow?.(args.detectMachine, args.provider, { signal }),
      transport.refreshAgents?.(args.detectMachine)
    ]);
  } catch {
    // Best-effort refresh; runtime save already committed on backend.
  }
  return { ok: true, runtime: saved, note: 'Reset to auto-detect' };
}
