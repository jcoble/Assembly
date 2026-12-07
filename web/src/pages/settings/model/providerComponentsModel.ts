/**
 * Pure version comparison and external-manager display helpers for `ProviderComponentsSection`.
 * Zero Svelte runes and zero `@/` runtime imports so Node unit tests exercise directly.
 */

import { isVersionNewer } from '../../../shared/lib/semver.ts';
import type { UnifiedProviderEntry, UnifiedProviderHost } from './unifiedProviders.ts';

export function hasNewerComponentVersion(
  latest: string | null | undefined,
  installed: string | null | undefined
): boolean {
  return isVersionNewer(latest, installed);
}

export function isExternalCliManager(manager: string | null | undefined): boolean {
  const normalized = (manager ?? '').trim().toLowerCase();
  return normalized === 'homebrew' || normalized === 'system';
}

export function describeCliComponentSubtext(
  entry: Pick<UnifiedProviderEntry, 'id' | 'cliBinaryName' | 'homebrewCask' | 'hasExternalAdapter'>,
  host: Pick<UnifiedProviderHost, 'manager' | 'cliPath'>
): string {
  const mgr = (host.manager ?? '').trim().toLowerCase();
  if (mgr === 'homebrew') {
    if (entry.homebrewCask) {
      return `Managed via Homebrew — run brew upgrade --cask ${entry.homebrewCask}`;
    }
    if ((host.cliPath ?? '').includes('/Cellar/')) {
      return `Managed via Homebrew — run brew upgrade ${entry.cliBinaryName ?? entry.id}`;
    }
    return `Managed via Homebrew — run brew upgrade --cask ${entry.cliBinaryName ?? entry.id}`;
  }
  if (mgr === 'system') {
    return host.cliPath
      ? `Managed via system package (${host.cliPath})`
      : 'Managed via system package manager';
  }
  return host.cliPath || (entry.hasExternalAdapter ? 'Auto-detected on PATH' : 'Built-in ACP runtime');
}
