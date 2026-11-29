import type { WireSessionDto } from '@/shared/api';

export interface SessionKey {
  machine: string;
  id: string;
}

export function sessionKeyId(key: SessionKey): string {
  return `${key.machine}::${key.id}`;
}

export interface SessionSummary {
  id: string;
  title?: string | null;
  root?: string | null;
  checkoutRoot?: string | null;
  project?: string | null;
  projectId?: string | null;
  machine?: string | null;
  provider?: string | null;
  status?: string | null;
  updatedAt?: string | number | null;
  branch?: string | null;
  parentSessionId?: string | null;
}

export function normalizeSessionSummary(key: string, raw: WireSessionDto): SessionSummary | null {
  const id = raw.sessionId || raw.id || key;
  if (!id) return null;
  return {
    id,
    title: raw.title ?? null,
    root: raw.root ?? raw.checkoutRoot ?? null,
    checkoutRoot: raw.checkoutRoot ?? raw.root ?? null,
    project: raw.project ?? null,
    projectId: raw.projectId ?? null,
    machine: raw.machine ?? null,
    provider: raw.agent ?? raw.provider ?? null,
    status: raw.status ?? raw.state ?? null,
    updatedAt: raw.updatedAt ?? null,
    branch: raw.branch ?? null,
    parentSessionId: raw.parentSessionId ?? null
  };
}
