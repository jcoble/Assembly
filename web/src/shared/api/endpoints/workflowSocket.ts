import { socketClient } from '../socket/socketClient';

export async function fetchWorkflowSettings(machine?: string, options: { signal?: AbortSignal } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('workflow', 'settings', machine ? { machine } : {}, options);
}

export async function fetchWorkflowRuns(args: { project?: string; state?: string; after?: unknown; limit?: number; machine?: string } = {}, options: { signal?: AbortSignal; key?: string } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('workflow', 'runs', { ...args }, { channel: 'bulk', ...options });
}

export async function fetchWorkflowRun(args: { runId: string; after?: unknown; machine?: string }, options: { signal?: AbortSignal; key?: string } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('workflow', 'run', { ...args }, { channel: 'bulk', ...options });
}

export async function fetchWorkflowHistory(args: { runId: string; after?: unknown; limit?: number; machine?: string }, options: { signal?: AbortSignal } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('workflow', 'history', { ...args }, { channel: 'bulk', ...options });
}

export async function fetchWorkflowDefinitions(args: { project?: string; after?: unknown; limit?: number; machine?: string } = {}, options: { signal?: AbortSignal } = {}): Promise<Record<string, unknown>> {
  return await socketClient.call('workflow', 'definitions', { ...args }, { channel: 'bulk', ...options });
}
