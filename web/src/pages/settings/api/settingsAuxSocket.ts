/**
 * settingsAuxSocket.ts — typed `backendGap()` endpoints for Settings capabilities
 * whose `.NET` RPCs do not exist yet, keeping 100% of the 1:1 UI controls intact.
 */

import { backendGap } from '@/shared/api';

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

export async function listInstalledFontFamilies(
  _signal?: AbortSignal
): Promise<InstalledFontsResult> {
  return backendGap(
    'fonts',
    'listInstalledFamilies',
    'tauriSource.ts:listInstalledFontFamiliesFromTauri'
  );
}

export async function readHelperSettings(_signal?: AbortSignal): Promise<HelperSettingsView> {
  return backendGap('helper', 'readSettings', 'tauriSource.ts:readHelperSettingsFromTauri');
}

export async function writeHelperSettings(
  _args: { vendor: HelperVendor | null; model: string; route: HelperRoute },
  _signal?: AbortSignal
): Promise<void> {
  return backendGap('helper', 'writeSettings', 'tauriSource.ts:writeHelperSettingsFromTauri');
}

export async function setHelperKey(
  _vendor: HelperVendor,
  _key: string,
  _signal?: AbortSignal
): Promise<void> {
  return backendGap('helper', 'setKey', 'tauriSource.ts:setHelperKeyFromTauri');
}

export async function testHelperConnection(_signal?: AbortSignal): Promise<{ message: string }> {
  return backendGap('helper', 'test', 'tauriSource.ts:testHelperFromTauri');
}
