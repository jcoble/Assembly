import { socketClient } from '../socket/socketClient';
import { isSocketAbort } from '../socket/socketCallError';
import type { TopicEvent } from '../socket/socketFrames';
import type { ExpectedSourceDto, GitOperationHostDto, GitOperationStatusDto } from './gitDto';

export type GitOperationAction =
  | 'fetch'
  | 'pull'
  | 'push'
  | 'publish'
  | 'createPr'
  | 'review'
  | 'reply'
  | 'comment'
  | 'merge'
  | 'draftCommitMessage'
  | 'draftPr'
  | 'draftReview'
  | 'createProject'
  | 'prepareProjectFolder';

export function isTerminalGitOperation(state: string): boolean {
  return state === 'succeeded' || state === 'failed' || state === 'cancelled' || state === 'uncertain';
}

function compactArgs(raw: Record<string, unknown>): Record<string, unknown> {
  const out: Record<string, unknown> = {};
  for (const [key, value] of Object.entries(raw)) {
    if (value !== undefined) out[key] = value;
  }
  return out;
}

function createOperationId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  const bytes = new Uint8Array(16);
  if (typeof crypto !== 'undefined' && typeof crypto.getRandomValues === 'function') {
    crypto.getRandomValues(bytes);
  } else {
    for (let i = 0; i < 16; i += 1) bytes[i] = Math.floor(Math.random() * 256);
  }
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = [...bytes].map((b) => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

export async function fetchGitOperationHost(
  args: {
    session?: string | null;
    action: GitOperationAction;
    projectId?: string | null;
    expectedSource?: ExpectedSourceDto | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitOperationHostDto> {
  return await socketClient.call<GitOperationHostDto>('git', 'operation_host', compactArgs(args), options);
}

export async function startGitOperation(
  args: {
    instanceId: string;
    operationId: string;
    session?: string | null;
    action: GitOperationAction;
    args: Record<string, unknown>;
    expectedSource?: ExpectedSourceDto | null;
    expectedCheckoutRoot?: string | null;
    projectId?: string | null;
    expectedRepository?: string | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitOperationStatusDto> {
  return await socketClient.call<GitOperationStatusDto>('git', 'start', compactArgs(args), options);
}

export async function fetchGitOperationStatus(
  args: {
    operationId: string;
    instanceId?: string | null;
    session?: string | null;
    action?: GitOperationAction;
    projectId?: string | null;
    expectedSource?: ExpectedSourceDto | null;
  },
  options: { signal?: AbortSignal } = {}
): Promise<GitOperationStatusDto> {
  return await socketClient.call<GitOperationStatusDto>('git', 'operation', compactArgs(args), options);
}

export async function cancelGitOperation(args: {
  operationId: string;
  instanceId?: string | null;
  session?: string | null;
  action?: GitOperationAction;
  projectId?: string | null;
  expectedSource?: ExpectedSourceDto | null;
}): Promise<void> {
  await socketClient.call('git', 'cancel', compactArgs(args));
}

export async function releaseGitOperation(args: {
  operationId: string;
  instanceId?: string | null;
  session?: string | null;
  action?: GitOperationAction;
  projectId?: string | null;
  expectedSource?: ExpectedSourceDto | null;
}): Promise<void> {
  await socketClient.call('git', 'release', compactArgs(args));
}

export function subscribeGitOperation(
  machine: string,
  operationId: string,
  listener: (event: TopicEvent<GitOperationStatusDto>) => void
): () => void {
  return socketClient.subscribe<GitOperationStatusDto>('gitOperation', listener, {
    key: `${machine}/${operationId}`
  });
}

export interface GitOperationLaunchRequest {
  action: GitOperationAction;
  session?: string | null;
  projectId?: string | null;
  expectedSource?: ExpectedSourceDto | null;
  expectedCheckoutRoot?: string | null;
  expectedRepository?: string | null;
  args: Record<string, unknown>;
  onUpdate?: (status: GitOperationStatusDto) => void;
  onComplete: (status: GitOperationStatusDto) => void;
  onTransportError: (message: string, uncertain: boolean) => void;
}

export interface GitOperationHandle {
  readonly operationId: string;
  cancel: () => void;
  dispose: () => void;
}

/**
 * Push-only runner for `.NET` `git/start` + `gitOperation` topic lifecycle.
 * Subscribes before starting, ignores stale versions, releases on terminal state,
 * and uses zero raw `new Promise` or timers.
 */
export function launchGitOperation(request: GitOperationLaunchRequest): GitOperationHandle {
  const operationId = createOperationId();
  const controller = new AbortController();
  let disposed = false;
  let finished = false;
  let started = false;
  let lastVersion = -1;
  let host: GitOperationHostDto | null = null;
  let unsubscribe: (() => void) | null = null;

  function cleanup(): void {
    unsubscribe?.();
    unsubscribe = null;
  }

  async function sendRelease(activeHost: GitOperationHostDto): Promise<void> {
    try {
      await releaseGitOperation({
        operationId,
        instanceId: activeHost.instanceId,
        session: request.session,
        action: request.action,
        projectId: request.projectId,
        expectedSource: request.expectedSource
      });
    } catch {
      // Best-effort teardown when the socket drops or the owner already released.
    }
  }

  async function sendCancel(activeHost: GitOperationHostDto): Promise<void> {
    try {
      await cancelGitOperation({
        operationId,
        instanceId: activeHost.instanceId,
        session: request.session,
        action: request.action,
        projectId: request.projectId,
        expectedSource: request.expectedSource
      });
    } catch {
      // Best-effort cancellation; socket drops or completed ops settle via the stream.
    }
  }

  function releaseOwner(): void {
    if (!host) return;
    void sendRelease(host);
  }

  function acceptStatus(status: GitOperationStatusDto): void {
    if (disposed || finished || !host) return;
    if (
      status.operationId !== operationId ||
      status.instanceId !== host.instanceId ||
      status.machine !== host.machine
    ) {
      finished = true;
      cleanup();
      request.onTransportError('The operation owner changed. Refresh before trying again.', true);
      return;
    }
    if (status.version <= lastVersion) return;
    lastVersion = status.version;
    request.onUpdate?.(status);
    if (isTerminalGitOperation(status.state)) {
      finished = true;
      cleanup();
      releaseOwner();
      request.onComplete(status);
    }
  }

  async function sendStart(): Promise<void> {
    if (disposed || finished || !host) return;
    try {
      const initial = await startGitOperation(
        {
          instanceId: host.instanceId,
          operationId,
          session: request.session,
          action: request.action,
          args: request.args,
          expectedSource: request.expectedSource,
          expectedCheckoutRoot: request.expectedCheckoutRoot,
          projectId: request.projectId,
          expectedRepository: request.expectedRepository
        },
        { signal: controller.signal }
      );
      acceptStatus(initial);
    } catch (error) {
      if (disposed || finished) return;
      if (isSocketAbort(error)) {
        finished = true;
        cleanup();
        request.onTransportError('This operation may have completed. Refresh before trying again.', true);
        return;
      }
      finished = true;
      cleanup();
      const message = error instanceof Error ? error.message : String(error);
      const uncertain = /uncertain|timeout|unreachable/i.test(message);
      request.onTransportError(message, uncertain);
    }
  }

  async function reconcileOnEmptyState(): Promise<void> {
    if (disposed || finished || !host) return;
    try {
      const status = await fetchGitOperationStatus(
        {
          operationId,
          instanceId: host.instanceId,
          session: request.session,
          action: request.action,
          projectId: request.projectId,
          expectedSource: request.expectedSource
        },
        { signal: controller.signal }
      );
      acceptStatus(status);
    } catch (error) {
      if (disposed || finished) return;
      finished = true;
      cleanup();
      const message = error instanceof Error ? error.message : String(error);
      request.onTransportError(`Operation outcome is uncertain. ${message}`, true);
    }
  }

  async function boot(): Promise<void> {
    try {
      const resolved = await fetchGitOperationHost(
        {
          session: request.session,
          action: request.action,
          projectId: request.projectId,
          expectedSource: request.expectedSource
        },
        { signal: controller.signal }
      );
      if (disposed || finished) return;
      if (!resolved.instanceId || !resolved.machine) {
        finished = true;
        request.onTransportError('Invalid Git operation owner.', false);
        return;
      }
      host = resolved;
      unsubscribe = subscribeGitOperation(resolved.machine, operationId, (event) => {
        if (disposed || finished) return;
        if (event.type === 'error') {
          finished = true;
          cleanup();
          request.onTransportError(event.message || 'Operation subscription was refused.', started);
          return;
        }
        if (event.type === 'state') {
          if (!started) {
            started = true;
            void sendStart();
            return;
          }
          if (event.items.length === 0) {
            void reconcileOnEmptyState();
            return;
          }
          for (const entry of event.items) {
            if (entry.item) acceptStatus(entry.item);
          }
          return;
        }
        if (event.type === 'change' && event.item) {
          acceptStatus(event.item);
        }
      });
    } catch (error) {
      if (disposed || finished || isSocketAbort(error)) return;
      finished = true;
      const message = error instanceof Error ? error.message : String(error);
      request.onTransportError(message, false);
    }
  }

  void boot();

  return {
    operationId,
    cancel(): void {
      if (disposed || finished) return;
      if (!host || !started) {
        disposed = true;
        finished = true;
        controller.abort();
        cleanup();
        request.onComplete({
          operationId,
          instanceId: host?.instanceId ?? '',
          machine: host?.machine ?? '',
          version: Math.max(0, lastVersion + 1),
          state: 'cancelled',
          error: 'Operation cancelled.'
        });
        return;
      }
      void sendCancel(host);
    },
    dispose(): void {
      disposed = true;
      controller.abort();
      cleanup();
    }
  };
}
