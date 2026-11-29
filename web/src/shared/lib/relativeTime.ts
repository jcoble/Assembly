import { formatFullDateTime, formatMonthDayTime, formatMonthDayYear } from './dateFormat.ts';

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;
const JUST_NOW = MINUTE;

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

function parseStamp(value: string | null | undefined): Date | null {
  const trimmed = (value ?? '').trim();
  if (!trimmed) return null;
  const when = new Date(trimmed);
  return Number.isNaN(when.getTime()) ? null : when;
}

function isYesterday(when: Date, now: Date): boolean {
  const yesterday = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1);
  return (
    when.getFullYear() === yesterday.getFullYear() &&
    when.getMonth() === yesterday.getMonth() &&
    when.getDate() === yesterday.getDate()
  );
}

/** A stamp inside the last day as a relative distance ("5m ago"), older as a local date. */
export function formatLastActivity(
  lastActivity: string | null | undefined,
  nowInput: Date | number
): string {
  const when = parseStamp(lastActivity);
  if (!when) return '';
  const now = typeof nowInput === 'number' ? new Date(nowInput) : nowInput;
  const elapsed = now.getTime() - when.getTime();
  if (elapsed < JUST_NOW) return 'just now';
  if (elapsed < HOUR) return `${Math.floor(elapsed / MINUTE)}m ago`;
  if (elapsed < DAY) return `${Math.floor(elapsed / HOUR)}h ago`;
  if (isYesterday(when, now)) return 'yesterday';
  if (when.getFullYear() === now.getFullYear()) return formatMonthDayTime(when);
  return formatMonthDayYear(when);
}

/** Short age label ("now", "5m", "3h", "2d", "1w", "1mo", "1y"). */
export function formatAge(
  stamp: string | null | undefined,
  nowInput: Date | number
): string {
  const when = parseStamp(stamp);
  if (!when) return '';
  const now = typeof nowInput === 'number' ? new Date(nowInput) : nowInput;
  const elapsed = now.getTime() - when.getTime();
  if (elapsed < JUST_NOW) return 'now';
  if (elapsed < HOUR) return `${Math.floor(elapsed / MINUTE)}m`;
  if (elapsed < DAY) return `${Math.floor(elapsed / HOUR)}h`;
  if (elapsed < 7 * DAY) return `${Math.floor(elapsed / DAY)}d`;
  if (elapsed < 30 * DAY) return `${Math.floor(elapsed / (7 * DAY))}w`;
  if (elapsed < 365 * DAY) return `${Math.floor(elapsed / (30 * DAY))}mo`;
  return `${Math.floor(elapsed / (365 * DAY))}y`;
}

/** Full local date and time for tooltips. */
export function exactLocalTime(lastActivity: string | null | undefined): string {
  const when = parseStamp(lastActivity);
  return when ? formatFullDateTime(when) : '';
}
