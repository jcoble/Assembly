import type { EngineItem } from '@/shared/api';

export interface WorkflowRunSummary {
  id: string;
  machine: string;
  state: string;
  title: string;
  version: number;
  raw: Record<string, unknown>;
}

export function toWorkflowRunSummary(item: EngineItem): WorkflowRunSummary {
  const v = item.value;
  return {
    id: item.key.id,
    machine: item.key.machine,
    state: typeof v.state === 'string' ? v.state : 'unknown',
    title: typeof v.title === 'string' ? v.title : item.key.id,
    version: item.version,
    raw: v
  };
}
