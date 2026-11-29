/**
 * settingsAuxSocket.ts — `.NET` WebSocket RPCs for host font enumeration and
 * Utility Model (`helper/*`) settings, secure API-key storage, and live probes.
 */

import { socketClient } from '@/shared/api';

export type HelperRoute = 'cli' | 'api';
export type HelperVendor = string;

export interface InstalledFontsResult {
  families: string[];
  monospacedFamilies: string[];
}

export interface HelperSettingsView {
  route: HelperRoute;
  vendor: HelperVendor | null;
  model: string;
  hasKey: boolean;
  modelsByVendor: Record<string, string[]>;
}

export interface SetHelperKeyResult {
  hasKey: boolean;
}

export interface HelperTestResult {
  ok: boolean;
  message: string;
}

export async function listInstalledFontFamilies(
  signal?: AbortSignal
): Promise<InstalledFontsResult> {
  return await socketClient.call<InstalledFontsResult>(
    'fonts',
    'listInstalledFamilies',
    {},
    { signal, key: 'fonts:listInstalledFamilies' }
  );
}

export async function readHelperSettings(signal?: AbortSignal): Promise<HelperSettingsView> {
  return await socketClient.call<HelperSettingsView>(
    'helper',
    'readSettings',
    {},
    { signal, key: 'helper:readSettings' }
  );
}

export async function writeHelperSettings(
  args: { vendor: HelperVendor | null; model: string; route: HelperRoute },
  signal?: AbortSignal
): Promise<HelperSettingsView> {
  return await socketClient.call<HelperSettingsView>(
    'helper',
    'writeSettings',
    { ...args },
    { signal }
  );
}

export async function setHelperKey(
  vendor: HelperVendor,
  key: string,
  signal?: AbortSignal
): Promise<SetHelperKeyResult> {
  return await socketClient.call<SetHelperKeyResult>(
    'helper',
    'setKey',
    { vendor, key },
    { signal }
  );
}

export async function testHelperConnection(signal?: AbortSignal): Promise<HelperTestResult> {
  return await socketClient.call<HelperTestResult>(
    'helper',
    'test',
    {},
    { signal, key: 'helper:test' }
  );
}
