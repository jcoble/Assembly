export function toEpochMs(raw: number): number {
  return raw > 0 && raw < 1e12 ? raw * 1000 : raw;
}

export function formatRelativeAge(nowMs: number, updatedAt: number): string {
  const diffSec = Math.max(0, Math.floor((nowMs - toEpochMs(updatedAt)) / 1000));
  if (diffSec < 60) return 'now';
  const mins = Math.floor(diffSec / 60);
  if (mins < 60) return `${mins}m`;
  const hours = Math.floor(mins / 60);
  if (hours < 24) return `${hours}h`;
  const days = Math.floor(hours / 24);
  if (days < 365) return `${days}d`;
  return `${Math.floor(days / 365)}y`;
}

export function formatElapsed(nowMs: number, startedAt: number): string {
  const diffSec = Math.max(0, Math.floor((nowMs - toEpochMs(startedAt)) / 1000));
  if (diffSec < 60) return `${diffSec}s`;
  const mins = Math.floor(diffSec / 60);
  const secs = diffSec % 60;
  if (mins < 60) return `${mins}m ${secs}s`;
  const hours = Math.floor(mins / 60);
  const remMins = mins % 60;
  return `${hours}h ${remMins}m`;
}
