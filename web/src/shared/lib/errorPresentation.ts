import { BackendGapError, SocketCallError } from '@/shared/api';

export interface PresentedError {
  summary: string;
  detail: string | null;
  isGap: boolean;
}

export function presentError(err: unknown): PresentedError {
  if (err instanceof BackendGapError) {
    return {
      summary: `Not wired in .NET backend yet (${err.feature}/${err.operation})`,
      detail: err.legacySource,
      isGap: true
    };
  }
  if (err instanceof SocketCallError) {
    return {
      summary: err.message || `Backend error (${err.code})`,
      detail: err.machine ? `Machine: ${err.machine} (${err.code})` : err.code,
      isGap: false
    };
  }
  const message = err instanceof Error ? err.message : String(err);
  return { summary: message || 'Unexpected error', detail: null, isGap: false };
}
