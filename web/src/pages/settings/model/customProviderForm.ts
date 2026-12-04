/**
 * Pure form helpers for Add/Edit Custom ACP and OpenAI-Compatible providers.
 * Keeps presets, slug/env/arg parsing, and stale-async generation guards testable without Svelte.
 */

export type OpenAiPresetId = 'openrouter' | 'openscale' | 'ollama' | 'custom';

export interface OpenAiPreset {
  id: OpenAiPresetId;
  label: string;
  baseUrl: string;
  requiresKey: boolean;
  defaultDisplayName: string;
  placeholderModel: string;
}

export const OPENAI_PRESETS: readonly OpenAiPreset[] = [
  {
    id: 'openrouter',
    label: 'OpenRouter',
    baseUrl: 'https://openrouter.ai/api/v1',
    requiresKey: true,
    defaultDisplayName: 'OpenRouter',
    placeholderModel: 'openai/gpt-4o-mini'
  },
  {
    id: 'openscale',
    label: 'OpenScale',
    baseUrl: 'https://api.openscale.ai/v1',
    requiresKey: true,
    defaultDisplayName: 'OpenScale',
    placeholderModel: 'gpt-4o-mini'
  },
  {
    id: 'ollama',
    label: 'Ollama',
    baseUrl: 'http://127.0.0.1:11434/v1',
    requiresKey: false,
    defaultDisplayName: 'Ollama',
    placeholderModel: 'llama3.2'
  },
  {
    id: 'custom',
    label: 'Custom URL',
    baseUrl: '',
    requiresKey: true,
    defaultDisplayName: '',
    placeholderModel: 'my-model'
  }
];

export function findOpenAiPreset(id: string | null | undefined): OpenAiPreset {
  return OPENAI_PRESETS.find((preset) => preset.id === id) ?? OPENAI_PRESETS[3];
}

export function toProviderSlug(displayName: string): string {
  return displayName
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9_-]+/g, '-')
    .replace(/^[^a-z0-9]+/, '')
    .replace(/-+$/, '')
    .slice(0, 64);
}

export function parseArgsText(raw: string): string[] {
  const args: string[] = [];
  let current = '';
  let quote: '"' | "'" | null = null;
  for (let i = 0; i < raw.length; i += 1) {
    const ch = raw[i];
    if (quote) {
      if (ch === quote) quote = null;
      else current += ch;
      continue;
    }
    if (ch === '"' || ch === "'") {
      quote = ch;
      continue;
    }
    if (/\s/.test(ch)) {
      if (current.length > 0) {
        args.push(current);
        current = '';
      }
      continue;
    }
    current += ch;
  }
  if (current.length > 0) args.push(current);
  return args;
}

export function formatArgsText(args: readonly string[] | null | undefined): string {
  if (!args || args.length === 0) return '';
  return args
    .map((arg) => (/\s/.test(arg) ? `"${arg.replaceAll('"', '\\"')}"` : arg))
    .join(' ');
}

export function parseEnvLines(raw: string): { env: Record<string, string>; error: string | null } {
  const env: Record<string, string> = {};
  const lines = raw.split(/\r?\n/);
  for (let i = 0; i < lines.length; i += 1) {
    const line = lines[i].trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    if (eq <= 0) {
      return { env: {}, error: `Line ${i + 1}: use KEY=value format.` };
    }
    const key = line.slice(0, eq).trim();
    const value = line.slice(eq + 1);
    if (!key || /[\s=]/.test(key)) {
      return { env: {}, error: `Line ${i + 1}: invalid environment variable name.` };
    }
    env[key] = value;
  }
  return { env, error: null };
}

export function formatEnvLines(env: Readonly<Record<string, string>> | null | undefined): string {
  if (!env) return '';
  return Object.entries(env)
    .sort(([a], [b]) => a.localeCompare(b))
    .map(([key, value]) => `${key}=${value}`)
    .join('\n');
}

import type { ProviderAddArgsDto, ProviderRuntimeDto, ProviderUpdateArgsDto } from '@/shared/api';

export interface ProviderModalFields {
  displayName: string;
  slugId: string;
  command: string;
  argsText: string;
  envText: string;
  cliPath: string;
  detectedProtocol: number | null;
  preset: OpenAiPresetId;
  baseUrl: string;
  apiKey: string;
  hasStoredKey: boolean;
  clearKey: boolean;
  requiresKey: boolean;
  models: string[];
  defaultModel: string;
}

export function createDefaultModalFields(): ProviderModalFields {
  return {
    displayName: '',
    slugId: '',
    command: '',
    argsText: '',
    envText: '',
    cliPath: '',
    detectedProtocol: null,
    preset: 'openrouter',
    baseUrl: 'https://openrouter.ai/api/v1',
    apiKey: '',
    hasStoredKey: false,
    clearKey: false,
    requiresKey: true,
    models: [],
    defaultModel: ''
  };
}

export function modalFieldsFromRuntime(
  data: ProviderRuntimeDto,
  fallbackId: string
): { tab: 'custom' | 'openai'; fields: ProviderModalFields } {
  const fields = createDefaultModalFields();
  fields.displayName = data.name ?? fallbackId;
  fields.slugId = data.provider;
  const tab: 'custom' | 'openai' = data.isApiKey || data.origin === 'openai' ? 'openai' : 'custom';
  if (tab === 'openai') {
    fields.preset = (data.api?.preset as OpenAiPresetId | null) ?? 'custom';
    fields.baseUrl = data.api?.baseUrl ?? '';
    fields.models = [...(data.api?.models ?? [])];
    fields.defaultModel = data.api?.defaultModel ?? fields.models[0] ?? '';
    fields.requiresKey = data.api?.requiresKey ?? true;
    fields.hasStoredKey = Boolean(data.hasKey);
  } else {
    fields.command = data.command ?? '';
    fields.argsText = formatArgsText(data.args);
    fields.envText = formatEnvLines(data.env);
    fields.cliPath = data.settings.binaryPath ?? '';
    fields.detectedProtocol = data.acpVersion ?? null;
  }
  return { tab, fields };
}

export interface ProviderFormDraft {
  mode: 'add' | 'edit';
  origin: 'custom' | 'openai';
  machine: string;
  revision: string;
  displayName: string;
  slugId: string;
  command: string;
  argsText: string;
  envText: string;
  cliPath: string;
  protocolVersion: number | null;
  preset: OpenAiPresetId;
  baseUrl: string;
  apiKey: string;
  clearKey: boolean;
  requiresKey: boolean;
  models: readonly string[];
  defaultModel: string;
  reservedProviderIds?: ReadonlySet<string>;
}

export function validateReservedProviderId(
  slugId: string,
  reservedProviderIds?: ReadonlySet<string>
): string | null {
  const normalized = slugId.trim().toLowerCase();
  if (!normalized || !reservedProviderIds) return null;
  if (reservedProviderIds.has(normalized)) {
    return `“${normalized}” is a reserved built-in provider ID. Use the built-in card or pick another slug.`;
  }
  return null;
}

export type BuiltProviderPayload =
  | { ok: false; error: string }
  | { ok: true; kind: 'add'; payload: ProviderAddArgsDto }
  | { ok: true; kind: 'update'; payload: ProviderUpdateArgsDto };

export const SUBSCRIPTION_ONLY_PROVIDER_ERROR =
  'Anthropic and Google stay subscription sign-in only. Use the built-in Claude Code or Antigravity provider instead.';

export function isSubscriptionOnlyHost(host: string): boolean {
  const normalized = host.trim().replace(/\.+$/, '').toLowerCase();
  if (!normalized) return false;
  if (normalized === 'anthropic.com' || normalized.endsWith('.anthropic.com')) return true;
  if (
    normalized === 'generativelanguage.googleapis.com' ||
    normalized.endsWith('.generativelanguage.googleapis.com')
  ) {
    return true;
  }
  if (
    normalized === 'aiplatform.googleapis.com' ||
    normalized.endsWith('-aiplatform.googleapis.com') ||
    normalized.endsWith('.aiplatform.googleapis.com')
  ) {
    return true;
  }
  return false;
}

export function validateOpenAiBaseUrl(rawUrl: string): string | null {
  const trimmed = rawUrl.trim();
  if (!trimmed) return 'Base URL is required.';
  let parsed: URL;
  try {
    parsed = new URL(trimmed);
  } catch {
    return 'Base URL must be a valid http:// or https:// URL.';
  }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    return 'Base URL must use http:// or https://.';
  }
  if (!parsed.hostname) return 'Base URL must include a host.';
  if (parsed.username || parsed.password) {
    return 'Base URL must not include embedded credentials.';
  }
  if (parsed.search || parsed.hash) {
    return 'Base URL must not include query parameters or fragments.';
  }
  if (isSubscriptionOnlyHost(parsed.hostname)) {
    return SUBSCRIPTION_ONLY_PROVIDER_ERROR;
  }
  return null;
}

export function buildProviderSubmitPayload(draft: ProviderFormDraft): BuiltProviderPayload {
  const name = draft.displayName.trim();
  const id = draft.slugId.trim();
  if (!name) return { ok: false, error: 'Display name is required.' };
  if (!id) return { ok: false, error: 'Provider ID is required.' };
  if (draft.mode === 'add') {
    const reservedError = validateReservedProviderId(id, draft.reservedProviderIds);
    if (reservedError) return { ok: false, error: reservedError };
  }

  if (draft.origin === 'openai') {
    const baseUrl = draft.baseUrl.trim();
    const urlError = validateOpenAiBaseUrl(baseUrl);
    if (urlError) return { ok: false, error: urlError };
    const api = {
      baseUrl,
      models: [...draft.models],
      defaultModel: draft.defaultModel || draft.models[0] || null,
      preset: draft.preset,
      requiresKey: draft.requiresKey
    };
    if (draft.mode === 'add') {
      return {
        ok: true,
        kind: 'add',
        payload: {
          machine: draft.machine,
          id,
          name,
          origin: 'openai',
          api,
          apiKey: draft.apiKey.trim() || null
        }
      };
    }
    return {
      ok: true,
      kind: 'update',
      payload: {
        machine: draft.machine,
        provider: id,
        expectedRevision: draft.revision,
        name,
        api,
        apiKey: draft.clearKey ? null : draft.apiKey.trim() || null,
        clearKey: draft.clearKey
      }
    };
  }

  const command = draft.command.trim();
  if (!command) return { ok: false, error: 'Executable command is required.' };
  const envCheck = parseEnvLines(draft.envText);
  if (envCheck.error) return { ok: false, error: envCheck.error };
  const args = parseArgsText(draft.argsText);
  if (draft.mode === 'add') {
    return {
      ok: true,
      kind: 'add',
      payload: {
        machine: draft.machine,
        id,
        name,
        origin: 'custom',
        command,
        args,
        env: Object.keys(envCheck.env).length > 0 ? envCheck.env : null,
        cli: draft.cliPath.trim() || null,
        protocolVersion: draft.protocolVersion
      }
    };
  }
  return {
    ok: true,
    kind: 'update',
    payload: {
      machine: draft.machine,
      provider: id,
      expectedRevision: draft.revision,
      name,
      command,
      args,
      env: envCheck.env,
      cli: draft.cliPath.trim(),
      protocolVersion: draft.protocolVersion
    }
  };
}

export interface StaleGuard {
  /** Cancels any previous operation and returns a fresh generation token + AbortSignal. */
  begin(): { generation: number; signal: AbortSignal };
  /** True only when the token still matches the latest active generation and has not been aborted. */
  isCurrent(generation: number, signal: AbortSignal): boolean;
  /** Invalidates and aborts any in-flight operation (e.g. on modal close or machine switch). */
  invalidate(): void;
}

export function createStaleGuard(): StaleGuard {
  let generation = 0;
  let controller: AbortController | null = null;
  return {
    begin() {
      controller?.abort();
      generation += 1;
      controller = new AbortController();
      return { generation, signal: controller.signal };
    },
    isCurrent(token: number, signal: AbortSignal) {
      return token === generation && !signal.aborted;
    },
    invalidate() {
      generation += 1;
      controller?.abort();
      controller = null;
    }
  };
}
