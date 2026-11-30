import { selectNativeSession, type HybridHostEvent } from '@/shared/native-host';
import { sessionDirectoryStore } from './sessionDirectoryStore.svelte';
import type { SessionSummary } from './sessionSummary';

class SessionSelectionStore {
  selectedId = $state<string | null>(null);
  readOnly = $state(false);
  offlineCached = $state(false);
  lastOpenError = $state<string | null>(null);
  #selectedOverride = $state<SessionSummary | null>(null);
  #committedId: string | null = null;
  #committedOverride: SessionSummary | null = null;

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
    this.lastOpenError = null;
    this.selectedId = id;
    this.#selectedOverride = known ?? {
      id,
      machine: resolvedMachine,
      title: title ?? null
    };
    selectNativeSession(id, resolvedMachine);
  }

  /**
   * Applies authoritative session transitions pushed from native GPUIKit `HybridFrame` without
   * echoing `selectNativeSession` back to the host.
   */
  syncFromNative(event: HybridHostEvent): void {
    if (event.type === 'sessionCommitted') {
      const known = sessionDirectoryStore.getById(event.id);
      const summary = known ?? {
        id: event.id,
        machine: event.machine,
        title: null
      };
      this.#committedId = event.id;
      this.#committedOverride = summary;
      this.selectedId = event.id;
      this.#selectedOverride = summary;
      this.readOnly = event.readOnly;
      this.offlineCached = event.offlineCached;
      this.lastOpenError = null;
      return;
    }
    if (event.type === 'sessionOpenFailed') {
      this.selectedId = this.#committedId;
      this.#selectedOverride = this.#committedOverride;
      this.lastOpenError = event.message;
    }
  }

  clearOpenError(): void {
    this.lastOpenError = null;
  }
}

export const sessionSelectionStore = new SessionSelectionStore();
