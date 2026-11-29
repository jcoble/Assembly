/**
 * Pure presentation helpers for WorkflowRunsDrawer and WorkflowOwnerInbox.
 */
import type { SessionSummary } from '@/entities/session';
import type { WorkflowNodeRunRecord, WorkflowNodeState, WorkflowRunRecord } from './workflowRecords';
import type { WorkflowStepStatus } from '../ui/WorkflowStepDetails.svelte';

export const WORKFLOW_LIVE_NODE_STATES: readonly WorkflowNodeState[] = ['starting', 'running'];

export function orderWorkflowNodes(run: WorkflowRunRecord): WorkflowNodeRunRecord[] {
  const byId = new Map(run.nodes.map((node) => [node.nodeId, node]));
  const ordered: WorkflowNodeRunRecord[] = [];
  const visited = new Set<string>();
  function visit(id: string): void {
    if (visited.has(id)) return;
    visited.add(id);
    const node = byId.get(id);
    if (!node) return;
    run.definition.nodes.find((item) => item.id === id)?.dependsOn.forEach(visit);
    ordered.push(node);
  }
  run.definition.nodes.forEach((node) => visit(node.id));
  return ordered;
}

export function workflowNodeElapsed(node: WorkflowNodeRunRecord, now: number): string {
  if (!node.startedAtMs) return '';
  const end = node.finishedAtMs ?? (WORKFLOW_LIVE_NODE_STATES.includes(node.state) ? now : null);
  if (end === null) return '';
  const seconds = Math.max(0, Math.floor((end - node.startedAtMs) / 1000));
  if (seconds < 60) return `${seconds}s`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes}m ${String(seconds % 60).padStart(2, '0')}s`;
  return `${Math.floor(minutes / 60)}h ${String(minutes % 60).padStart(2, '0')}m`;
}

export function workflowRunTitle(run: WorkflowRunRecord): string {
  return (run.inputSnapshot as { task?: { title?: string } }).task?.title ?? run.definition.name;
}

export function workflowRunTone(run: WorkflowRunRecord): 'live' | 'good' | 'bad' | 'attention' | 'neutral' {
  if (run.state === 'failed') return 'bad';
  if (run.state === 'completed') return 'good';
  if (run.state === 'cancelled') return 'neutral';
  return run.state === 'waiting-approval' || run.state === 'waiting-input' ? 'attention' : 'live';
}

export function workflowStepTitle(run: WorkflowRunRecord, nodeId: string): string {
  return run.definition.nodes.find((item) => item.id === nodeId)?.title ?? nodeId;
}

export function workflowStepMeta(node: WorkflowNodeRunRecord, now: number): string {
  return [node.provider, node.roleId, workflowNodeElapsed(node, now)].filter(Boolean).join(' · ');
}

export function workflowFailedUpstream(
  run: WorkflowRunRecord,
  nodeId: string,
  seen = new Set<string>()
): string | null {
  for (const id of run.definition.nodes.find((item) => item.id === nodeId)?.dependsOn ?? []) {
    if (seen.has(id)) continue;
    seen.add(id);
    if (run.nodes.find((node) => node.nodeId === id)?.state === 'failed') return id;
    const further = workflowFailedUpstream(run, id, seen);
    if (further) return further;
  }
  return null;
}

export function workflowStepStatus(
  run: WorkflowRunRecord,
  node: WorkflowNodeRunRecord,
  now: number
): WorkflowStepStatus {
  const time = workflowNodeElapsed(node, now);
  switch (node.state) {
    case 'completed':
      return { chip: null, tone: 'good', summary: time ? `Completed in ${time}` : 'Completed', notRun: false };
    case 'failed':
      return { chip: 'failed', tone: 'bad', summary: node.failure?.message ?? 'Failed', notRun: false };
    case 'starting':
    case 'running':
      return { chip: 'running', tone: 'live', summary: time ? `Running for ${time}` : 'Starting', notRun: false };
    case 'ready':
    case 'queued':
      return { chip: 'queued', tone: 'live', summary: 'Queued to start', notRun: false };
    case 'waiting-approval':
      return { chip: 'needs approval', tone: 'attention', summary: 'Waiting for your approval', notRun: false };
    case 'waiting-input':
      return {
        chip: 'needs you',
        tone: 'attention',
        summary: node.failure?.message ?? 'Waiting for your answer',
        notRun: false
      };
    case 'skipped':
      return { chip: null, tone: 'count', summary: 'Skipped', notRun: true };
  }
  if (node.startedAtMs) {
    return {
      chip: 'stopped',
      tone: 'neutral',
      summary: node.failure?.message ?? 'Stopped before it finished',
      notRun: false
    };
  }
  const failed = workflowFailedUpstream(run, node.nodeId);
  if (failed) {
    return { chip: null, tone: 'count', summary: `Not run — ${workflowStepTitle(run, failed)} failed`, notRun: true };
  }
  if (['completed', 'failed', 'cancelled'].includes(run.state)) {
    return { chip: null, tone: 'count', summary: 'Not run — the run stopped first', notRun: true };
  }
  const waitingOn = run.definition.nodes
    .find((item) => item.id === node.nodeId)
    ?.dependsOn.find((id) => !['completed', 'skipped'].includes(run.nodes.find((other) => other.nodeId === id)?.state ?? ''));
  return {
    chip: null,
    tone: 'count',
    summary: waitingOn ? `Waits for ${workflowStepTitle(run, waitingOn)}` : 'Waiting to start',
    notRun: false
  };
}

export function workflowStoppedLine(
  run: WorkflowRunRecord,
  node: WorkflowNodeRunRecord | null
): string | null {
  if (run.state !== 'failed' || !node) return null;
  const why = node.failure?.message;
  return why
    ? `Stopped at ${workflowStepTitle(run, node.nodeId)}: ${why.charAt(0).toLowerCase()}${why.slice(1)}`
    : `Stopped at ${workflowStepTitle(run, node.nodeId)}`;
}

export function workflowWaitingSessionLabel(session: SessionSummary): string {
  const st = (session.status ?? '').toLowerCase();
  if (st === 'waiting-approval') return 'Waiting for approval';
  return 'Waiting for your answer';
}
