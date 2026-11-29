import { selectNativeSession } from '@/shared/native-host';
import { sessionDirectoryStore } from './sessionDirectoryStore.svelte';
import type { SessionSummary } from './sessionSummary';

class SessionSelectionStore {
  selectedId = $state<string | null>(null);
  #selectedOverride = $state<SessionSummary | null>(null);

  get selected(): SessionSummary | null {
    if (!this.selectedId) return null;
    return sessionDirectoryStore.getById(this.selectedId) ?? this.#selectedOverride;
  }

  autoSelectFirstLocal(sessions: SessionSummary[]): void {
    if (this.selectedId || sessions.length === 0) return;
    const first = sessions.find((s) => !s.machine) ?? sessions[0];
    if (first) this.select(first.id, first.machine ?? null, first.title ?? null);
  }

  select(id: string, machine?: string | null, title?: string | null): void {
    const known = sessionDirectoryStore.getById(id);
    const resolvedMachine = machine !== undefined ? machine : (known?.machine ?? null);
    this.selectedId = id;
    this.#selectedOverride = known ?? {
      id,
      machine: resolvedMachine,
      title: title ?? null
    };
    selectNativeSession(id, resolvedMachine);
  }
}

export const sessionSelectionStore = new SessionSelectionStore();
