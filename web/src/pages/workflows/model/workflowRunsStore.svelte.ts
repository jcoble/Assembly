/**
 * Ephemeral UI state for the Workflows drawer in the Agents panel.
 */
import type { WorkflowFilter, WorkflowRunRecord } from './workflowRecords';

export interface WorkflowRunsStoreState {
  runs: WorkflowRunRecord[];
  selectedWorkflowRunId: string | null;
  selectedNodeId: string | null;
  query: string;
  filter: WorkflowFilter;
  loading: boolean;
  error: string | null;
  unavailableReason: string | null;
  activated: boolean;
}

export const workflowRunsState = $state<WorkflowRunsStoreState>({
  runs: [],
  selectedWorkflowRunId: null,
  selectedNodeId: null,
  query: '',
  filter: 'all',
  loading: false,
  error: null,
  unavailableReason: null,
  activated: false
});

export function resetWorkflowRunsStore(): void {
  workflowRunsState.runs = [];
  workflowRunsState.selectedWorkflowRunId = null;
  workflowRunsState.selectedNodeId = null;
  workflowRunsState.query = '';
  workflowRunsState.filter = 'all';
  workflowRunsState.loading = false;
  workflowRunsState.error = null;
  workflowRunsState.unavailableReason = null;
  workflowRunsState.activated = false;
}

let loadError: string | null = null;

export function beginWorkflowRunsLoad(): void {
  workflowRunsState.loading = true;
  workflowRunsState.unavailableReason = null;
  workflowRunsState.activated = true;
}

export function applyWorkflowRunSnapshots(runs: WorkflowRunRecord[] | null): void {
  const current = new Map(workflowRunsState.runs.map((run) => [run.id, run]));
  workflowRunsState.runs =
    runs?.map((run) => {
      const newer = current.get(run.id);
      return newer && newer.lastSequence > run.lastSequence ? newer : run;
    }) ?? [];
  workflowRunsState.loading = false;
  if (workflowRunsState.error === loadError) workflowRunsState.error = null;
  workflowRunsState.unavailableReason = runs === null ? 'Workflow runs are available in the desktop app.' : null;
  workflowRunsState.activated = true;
  if (
    workflowRunsState.selectedWorkflowRunId &&
    !workflowRunsState.runs.some((run) => run.id === workflowRunsState.selectedWorkflowRunId)
  ) {
    workflowRunsState.selectedWorkflowRunId = workflowRunsState.runs[0]?.id ?? null;
    workflowRunsState.selectedNodeId = null;
  }
}

export function failWorkflowRunsLoad(message: string): void {
  workflowRunsState.loading = false;
  workflowRunsState.error = loadError = message;
  workflowRunsState.unavailableReason = null;
  workflowRunsState.activated = true;
}

export function upsertWorkflowRunSnapshot(run: WorkflowRunRecord): void {
  const index = workflowRunsState.runs.findIndex((candidate) => candidate.id === run.id);
  if (index < 0) workflowRunsState.runs = [...workflowRunsState.runs, run];
  else if (run.lastSequence >= workflowRunsState.runs[index].lastSequence) workflowRunsState.runs[index] = run;
  workflowRunsState.loading = false;
  workflowRunsState.unavailableReason = null;
  workflowRunsState.activated = true;
  if (!workflowRunsState.selectedWorkflowRunId) workflowRunsState.selectedWorkflowRunId = run.id;
}

export function selectWorkflowRunId(workflowRunId: string | null): void {
  workflowRunsState.selectedWorkflowRunId = workflowRunId;
  workflowRunsState.selectedNodeId = null;
}

export function selectedWorkflowRunRecord(): WorkflowRunRecord | null {
  const id = workflowRunsState.selectedWorkflowRunId;
  return id ? workflowRunsState.runs.find((run) => run.id === id) ?? null : null;
}

export function filteredWorkflowRunRecords(): WorkflowRunRecord[] {
  const query = workflowRunsState.query.trim().toLowerCase();
  const filter = workflowRunsState.filter;
  return workflowRunsState.runs.filter((run) => {
    const matchesQuery =
      !query ||
      run.definition.name.toLowerCase().includes(query) ||
      run.workflowId.toLowerCase().includes(query) ||
      run.id.toLowerCase().includes(query);
    if (!matchesQuery) return false;
    if (filter === 'active') return ['queued', 'running', 'paused'].includes(run.state);
    if (filter === 'waiting') return ['waiting-approval', 'waiting-input'].includes(run.state);
    if (filter === 'failed') return run.state === 'failed';
    if (filter === 'completed') return ['completed', 'cancelled'].includes(run.state);
    return true;
  });
}
