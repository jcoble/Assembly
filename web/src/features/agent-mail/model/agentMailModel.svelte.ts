import { createAbortScope } from '@/shared/lib';
import type { SessionSummary } from '@/entities/session';
import type { AgentMailCut } from './agentMailRecords';

/** Resolve a message participant identity (`machine:sessionId`) against known sessions. */
export function resolveAgentMailSession(
  identity: string,
  sessions: readonly SessionSummary[],
  localEngineMachine: string | null
): SessionSummary | null {
  const separator = identity.indexOf(':');
  const machine = separator < 0 ? null : identity.slice(0, separator);
  const sessionId = identity.slice(separator + 1);
  return (
    sessions.find((session) => {
      if (session.id !== sessionId) return false;
      if (machine === null) return true;
      const sessionMachine = session.machine ?? localEngineMachine ?? 'local';
      return sessionMachine === machine || (!session.machine && (machine === 'local' || machine === localEngineMachine));
    }) ?? null
  );
}

/** .NET `messages/page` accepts `limit` in 1..200. */
export function agentMailReloadLimit(loaded: number): number {
  return Math.min(200, Math.max(100, loaded));
}

export interface AgentMailSessionRef {
  machine: string;
  id: string;
}

export function createAgentMailUnreadTracker(
  count: (
    session: AgentMailSessionRef,
    seenCuts: AgentMailCut[],
    signal: AbortSignal
  ) => Promise<{ count: number; cut: AgentMailCut[] } | null>
) {
  const seenCutsBySession = new Map<string, AgentMailCut[]>();
  const scope = createAbortScope();
  let session: AgentMailSessionRef | null = null;
  let unread = $state(0);

  function sessionKey(ref: AgentMailSessionRef): string {
    return `${ref.machine}:${ref.id}`;
  }

  async function refresh(selected: AgentMailSessionRef, signal: AbortSignal): Promise<void> {
    const key = sessionKey(selected);
    const cuts = seenCutsBySession.get(key);
    try {
      const result = await count(selected, cuts ?? [], signal);
      if (signal.aborted || !result) return;
      if (!cuts) {
        // First look captures the baseline cut without flagging historical traffic as unread.
        seenCutsBySession.set(key, result.cut);
        unread = 0;
      } else {
        unread = result.count;
      }
    } catch {
      // A disconnected machine will be counted again on the next change or selection.
    }
  }

  function changed(): void {
    const signal = scope.next();
    if (!session) return;
    void refresh(session, signal);
  }

  return {
    get unread(): number {
      return unread;
    },
    select(selected: AgentMailSessionRef | null): void {
      session = selected;
      unread = 0;
      changed();
    },
    changed,
    seen(cut?: AgentMailCut[]): void {
      scope.next();
      if (session && cut && cut.length > 0) {
        seenCutsBySession.set(sessionKey(session), cut);
      }
      unread = 0;
    },
    dispose(): void {
      scope.dispose();
      session = null;
    }
  };
}

class AgentMailFilterStore {
  runId = $state<string | null>(null);
  runMachine = $state<string | null>(null);
  runLabel = $state<string>('');

  setRunFilter(runId: string, label: string, runMachine?: string | null): void {
    this.runId = runId;
    this.runLabel = label;
    this.runMachine = runMachine ?? null;
  }

  clearRunFilter(): void {
    this.runId = null;
    this.runMachine = null;
    this.runLabel = '';
  }
}

export const agentMailFilterStore = new AgentMailFilterStore();
