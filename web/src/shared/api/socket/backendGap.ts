/**
 * Typed boundary for mac-command-bar capabilities whose .NET RPC does not exist yet.
 * Keeps 100% of the 1:1 Svelte UI intact while surfacing a calm, explicit error and giving
 * `grep backendGap web/src` an exact follow-up checklist for dotnet/.
 */

import { SocketCallError } from './socketCallError.ts';

export class BackendGapError extends SocketCallError {
  readonly feature: string;
  readonly operation: string;
  readonly legacySource: string;
  readonly isBackendGap = true;

  constructor(feature: string, operation: string, legacySource: string) {
    super('not_found', `Not wired in .NET backend yet: ${feature}/${operation}`);
    this.name = 'BackendGapError';
    this.feature = feature;
    this.operation = operation;
    this.legacySource = legacySource;
  }
}

export function backendGap(feature: string, operation: string, legacySource: string): never {
  throw new BackendGapError(feature, operation, legacySource);
}
