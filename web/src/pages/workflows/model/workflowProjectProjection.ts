/**
 * A project's progress, read from run records: its slices are the runs whose
 * `parent_task` input is the project's task key.
 */
import {
  workflowBoardColumn,
  workflowRunTask,
  type WorkflowBoardColumnId,
  type WorkflowStepGlyph
} from './workflowBoardProjection';
import type { WorkflowRunRecord } from './workflowRecords';

export interface WorkflowProjectSlice {
  key: string;
  title: string;
  number: string | null;
  run: WorkflowRunRecord;
  glyph: WorkflowStepGlyph;
}

export interface WorkflowProjectProgress {
  slices: WorkflowProjectSlice[];
  done: number;
  total: number;
  current: WorkflowProjectSlice | null;
}

const input = (run: WorkflowRunRecord, name: string): string | null => {
  const value = (run.inputSnapshot as { inputs?: Record<string, unknown> } | null)?.inputs?.[name];
  return typeof value === 'string' && value ? value : null;
};

export const workflowParentTask = (run: WorkflowRunRecord): string | null => input(run, 'parent_task');

export function workflowRunGlyph(run: WorkflowRunRecord): WorkflowStepGlyph {
  if (run.state.startsWith('waiting') || run.nodes.some((node) => node.state.startsWith('waiting'))) {
    return 'needs-you';
  }
  switch (run.state) {
    case 'completed':
      return 'passed';
    case 'running':
      return 'running';
    case 'failed':
      return 'failed';
    case 'cancelled':
      return 'stopped';
  }
  return 'waiting';
}

export interface WorkflowProjectIndex {
  children: Map<string, WorkflowRunRecord[]>;
  newest: Map<string, number>;
}

export function buildWorkflowProjectIndex(runs: readonly WorkflowRunRecord[]): WorkflowProjectIndex {
  const children = new Map<string, WorkflowRunRecord[]>();
  const newest = new Map<string, number>();
  for (const run of runs) {
    const key = workflowRunTask(run).key;
    if (!key) continue;
    newest.set(key, Math.max(newest.get(key) ?? run.createdAtMs, run.createdAtMs));
    const parent = workflowParentTask(run);
    if (!parent) continue;
    const siblings = children.get(parent);
    if (siblings) siblings.push(run);
    else children.set(parent, [run]);
  }
  return { children, newest };
}

export function buildWorkflowProjectProgress(
  project: WorkflowRunRecord,
  index: WorkflowProjectIndex
): WorkflowProjectProgress | null {
  const key = workflowRunTask(project).key;
  if (!key || (index.newest.get(key) ?? 0) > project.createdAtMs) return null;
  const latest = new Map<string, { first: number; run: WorkflowRunRecord }>();
  for (const run of index.children.get(key) ?? []) {
    const task = workflowRunTask(run).key;
    if (run.id === project.id || !task) continue;
    const seen = latest.get(task);
    latest.set(task, {
      first: Math.min(seen?.first ?? run.createdAtMs, run.createdAtMs),
      run: seen && seen.run.createdAtMs > run.createdAtMs ? seen.run : run
    });
  }
  if (!latest.size) return null;
  const slices = [...latest.entries()]
    .sort((a, b) => a[1].first - b[1].first)
    .map(([task, { run }]) => ({
      key: task,
      title: workflowRunTask(run).title,
      number: input(run, 'slice'),
      run,
      glyph: workflowRunGlyph(run)
    }));
  const done = slices.filter((slice) => slice.run.state === 'completed').length;
  return {
    slices,
    done,
    total: slices.length,
    current: slices.find((slice) => slice.run.state !== 'completed') ?? null
  };
}

export const workflowSliceCount = (progress: WorkflowProjectProgress): string =>
  `${progress.done} / ${progress.total} slices`;

export function workflowProjectColumn(
  run: WorkflowRunRecord,
  index: WorkflowProjectIndex
): WorkflowBoardColumnId {
  const progress = buildWorkflowProjectProgress(run, index);
  if (!progress) return workflowBoardColumn(run);
  return progress.current ? workflowBoardColumn(progress.current.run) : 'done';
}
