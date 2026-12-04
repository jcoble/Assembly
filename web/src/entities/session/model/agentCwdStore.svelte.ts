/**
 * Reactive store for live backend push topic `"agentCwd"`, global `autoFollow` preference,
 * per-session follow mode (`manual | following | paused | dismissed`), and opt-in
 * non-destructive Terminal folder selection.
 */

import { socketClient } from '@/shared/api';
import { preferencesStore } from '@/shared/config';
import {
  followModeAfterReturnToSession,
  normalizeAgentCwdChange,
  normalizeCheckoutPath,
  type AgentCwdChange,
  type AgentCwdFollowMode,
  type FolderViewTarget
} from './agentCwdTarget';

const AUTO_FOLLOW_STORAGE_KEY = 'assembly.agentCwd.autoFollow';
const AUTO_FOLLOW_PREF_KEY = 'agentCwd.autoFollow';

interface SessionFollowRecord {
  mode: AgentCwdFollowMode;
  folder: string | null;
}

function readPersistedAutoFollow(): boolean {
  if (typeof localStorage === 'undefined') return false;
  try {
    return localStorage.getItem(AUTO_FOLLOW_STORAGE_KEY) === 'true';
  } catch {
    return false;
  }
}

function writePersistedAutoFollow(enabled: boolean): void {
  if (typeof localStorage === 'undefined') return;
  try {
    localStorage.setItem(AUTO_FOLLOW_STORAGE_KEY, enabled ? 'true' : 'false');
  } catch {
    // Ignore storage quota or private-mode restrictions.
  }
}

class AgentCwdStore {
  #bySessionId = $state<Map<string, AgentCwdChange>>(new Map());
  #modesBySessionId = $state<Map<string, SessionFollowRecord>>(new Map());
  #resolvedProjectIdBySession = $state<Map<string, string>>(new Map());
  #sessionBaseRootBySession = $state<Map<string, string>>(new Map());
  #explicitTerminalBySession = $state<Map<string, FolderViewTarget>>(new Map());
  #autoFollow = $state<boolean>(readPersistedAutoFollow());
  #userToggledAutoFollow = false;
  #activeSessionId: string | null = null;
  error = $state<string | null>(null);
  #refCount = 0;
  #unsub: (() => void) | null = null;

  get autoFollow(): boolean {
    if (!this.#userToggledAutoFollow && preferencesStore.loaded) {
      const pref = preferencesStore.get<boolean>(AUTO_FOLLOW_PREF_KEY);
      if (typeof pref === 'boolean') return pref;
    }
    return this.#autoFollow;
  }

  forSession(sessionId: string | null | undefined): AgentCwdChange | null {
    if (!sessionId) return null;
    return this.#bySessionId.get(sessionId) ?? null;
  }

  followModeFor(sessionId: string | null | undefined): AgentCwdFollowMode {
    if (!sessionId) return 'manual';
    const record = this.#modesBySessionId.get(sessionId);
    if (!record) return 'manual';
    const current = this.#bySessionId.get(sessionId);
    if (!current?.observedFolder) return 'manual';
    if (
      record.mode === 'dismissed' &&
      record.folder &&
      normalizeCheckoutPath(record.folder) !== normalizeCheckoutPath(current.observedFolder)
    ) {
      return 'manual';
    }
    return record.mode;
  }

  resolvedProjectIdFor(sessionId: string | null | undefined): string | null {
    if (!sessionId) return null;
    return this.#resolvedProjectIdBySession.get(sessionId) ?? null;
  }

  sessionBaseRootFor(sessionId: string | null | undefined): string | null {
    if (!sessionId) return null;
    return this.#sessionBaseRootBySession.get(sessionId) ?? null;
  }

  explicitTerminalFolderFor(sessionId: string | null | undefined): FolderViewTarget | null {
    if (!sessionId) return null;
    return this.#explicitTerminalBySession.get(sessionId) ?? null;
  }

  setAutoFollow(enabled: boolean): void {
    this.#userToggledAutoFollow = true;
    this.#autoFollow = enabled;
    writePersistedAutoFollow(enabled);
    void this.#persistPreference(enabled);
  }

  async #persistPreference(enabled: boolean): Promise<void> {
    try {
      await preferencesStore.set(AUTO_FOLLOW_PREF_KEY, enabled);
    } catch {
      // Keep local persistence even when backend preference write is unavailable.
    }
  }

  setFollowMode(sessionId: string, mode: AgentCwdFollowMode): void {
    if (!sessionId) return;
    const next = new Map(this.#modesBySessionId);
    if (mode === 'manual') {
      next.delete(sessionId);
    } else {
      const folder = this.#bySessionId.get(sessionId)?.observedFolder ?? null;
      next.set(sessionId, { mode, folder });
    }
    this.#modesBySessionId = next;
  }

  switchViewToAgent(sessionId: string): void {
    this.setFollowMode(sessionId, 'following');
  }

  pauseFollowing(sessionId: string): void {
    this.setFollowMode(sessionId, 'paused');
  }

  returnToSession(sessionId: string): void {
    this.setFollowMode(sessionId, followModeAfterReturnToSession(this.autoFollow));
  }

  dismissBanner(sessionId: string): void {
    this.setFollowMode(sessionId, 'dismissed');
  }

  setResolvedProjectId(sessionId: string, projectId: string | null): void {
    if (!sessionId) return;
    const trimmed = (projectId ?? '').trim();
    const existing = this.#resolvedProjectIdBySession.get(sessionId) ?? '';
    if (existing === trimmed) return;
    const next = new Map(this.#resolvedProjectIdBySession);
    if (trimmed) next.set(sessionId, trimmed);
    else next.delete(sessionId);
    this.#resolvedProjectIdBySession = next;
  }

  setSessionBaseRoot(sessionId: string, rootPath: string | null): void {
    if (!sessionId) return;
    const trimmed = normalizeCheckoutPath(rootPath);
    const existing = this.#sessionBaseRootBySession.get(sessionId) ?? '';
    if (existing === trimmed) return;
    const next = new Map(this.#sessionBaseRootBySession);
    if (trimmed) next.set(sessionId, trimmed);
    else next.delete(sessionId);
    this.#sessionBaseRootBySession = next;
  }

  openTerminalInFolder(sessionId: string, target: FolderViewTarget): void {
    if (!sessionId) return;
    const next = new Map(this.#explicitTerminalBySession);
    next.set(sessionId, target);
    this.#explicitTerminalBySession = next;
  }

  clearExplicitTerminalFolder(sessionId: string): void {
    if (!sessionId || !this.#explicitTerminalBySession.has(sessionId)) return;
    const next = new Map(this.#explicitTerminalBySession);
    next.delete(sessionId);
    this.#explicitTerminalBySession = next;
  }

  syncActiveSession(selectedId: string | null): void {
    if (selectedId === this.#activeSessionId) return;
    const previousId = this.#activeSessionId;
    this.#activeSessionId = selectedId;
    if (previousId) {
      if (this.#modesBySessionId.has(previousId)) {
        const nextModes = new Map(this.#modesBySessionId);
        nextModes.delete(previousId);
        this.#modesBySessionId = nextModes;
      }
      if (this.#explicitTerminalBySession.has(previousId)) {
        const nextTerms = new Map(this.#explicitTerminalBySession);
        nextTerms.delete(previousId);
        this.#explicitTerminalBySession = nextTerms;
      }
    }
  }

  #clearSessionTransient(sessionId: string): void {
    // Only clear per-session follow mode when agent drift clears; preserve any explicit
    // opt-in terminal folder until the user clicks "Return to <session>" or switches sessions.
    if (this.#modesBySessionId.has(sessionId)) {
      const nextModes = new Map(this.#modesBySessionId);
      nextModes.delete(sessionId);
      this.#modesBySessionId = nextModes;
    }
  }

  acquire(): () => void {
    this.#refCount += 1;
    if (this.#refCount === 1) {
      this.#unsub = socketClient.subscribe<AgentCwdChange | null>('agentCwd', (event) => {
        if (event.type === 'state') {
          const next = new Map<string, AgentCwdChange>();
          for (const entry of event.items) {
            const normalized = normalizeAgentCwdChange(entry.key, entry.item);
            if (normalized) next.set(normalized.sessionId, normalized);
          }
          const removedIds: string[] = [];
          for (const existingId of this.#bySessionId.keys()) {
            if (!next.has(existingId)) removedIds.push(existingId);
          }
          this.#bySessionId = next;
          this.error = null;
          for (const id of removedIds) this.#clearSessionTransient(id);
        } else if (event.type === 'change') {
          const next = new Map(this.#bySessionId);
          const normalized = normalizeAgentCwdChange(event.key, event.item);
          if (!normalized) {
            const targetId = event.item?.sessionId || event.key;
            next.delete(targetId);
            this.#bySessionId = next;
            this.#clearSessionTransient(targetId);
          } else {
            next.set(normalized.sessionId, normalized);
            this.#bySessionId = next;
          }
          this.error = null;
        } else if (event.type === 'error') {
          this.error = event.message;
        }
      });
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this.#refCount = Math.max(0, this.#refCount - 1);
      if (this.#refCount === 0) {
        this.#unsub?.();
        this.#unsub = null;
      }
    };
  }
}

export const agentCwdStore = new AgentCwdStore();
