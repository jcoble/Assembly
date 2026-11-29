import { isSocketAbort } from '@/shared/api';
import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
import { createAbortScope } from '@/shared/lib';
import {
  fetchSessionRailPage,
  markSessionState,
  subscribeSessionRailInvalidations
} from '../api/sessionRailSocket';
import {
  SESSION_RAIL_FILTER_DEBOUNCE_MS,
  SESSION_RAIL_MAX_HELD,
  SESSION_RAIL_PAGE_SIZE
} from '../config/sessionRailPaging';
import { cursorForEntry, isProjectDoneShelf, toRailListItems } from './sessionRailListItems';
import {
  DEFAULT_RAIL_VIEW,
  EMPTY_RAIL_FILTERS,
  normalizeRailFilters,
  normalizeRailView,
  type RailArgs,
  type RailCursor,
  type RailEntry,
  type RailFilters,
  type RailListItem,
  type RailTotals,
  type RailView,
  type SessionMarkState
} from './sessionRailView';

type ReadMode = 'top' | 'more';

export class SessionRailStore {
  entries = $state<RailEntry[]>([]);
  totals = $state<RailTotals>({ needs: 0 });
  agents = $state<string[]>([]);
  next = $state<RailCursor | null>(null);
  ahead = $state<number>(0);

  filters = $state<RailFilters>({ ...EMPTY_RAIL_FILTERS });
  view = $state<RailView>({ ...DEFAULT_RAIL_VIEW, groupBy: { ...DEFAULT_RAIL_VIEW.groupBy } });
  folded = $state<string[]>([]);
  filterText = $state<string>('');

  loaded = $state<boolean>(false);
  loading = $state<boolean>(false);
  loadingMore = $state<boolean>(false);
  error = $state<string | null>(null);
  rowError = $state<string | null>(null);

  #activeRead: { id: number; mode: ReadMode } | null = null;
  #nextReadId = 0;
  #again = false;
  #anchorSessionId: string | null = null;
  #disposed = false;
  #reads = createAbortScope();
  #filterTimer: ReturnType<typeof setTimeout> | null = null;
  #prefsRestored = false;
  #prefsDirty = false;
  #unsubTopic: (() => void) | null = null;

  get listItems(): RailListItem[] {
    return toRailListItems(this.entries, this.folded, this.view);
  }

  get hasMore(): boolean {
    return this.next !== null;
  }

  start(): () => void {
    this.#disposed = false;
    this.#reads = createAbortScope();
    this.#unsubTopic = subscribeSessionRailInvalidations((event) => {
      if (this.#disposed) return;
      if (event.type === 'state' || event.type === 'change') {
        this.#requestRefresh();
      } else if (event.type === 'error') {
        this.error = event.message;
      }
    });
    this.#requestRefresh();
    return () => {
      this.#disposed = true;
      this.#activeRead = null;
      this.#again = false;
      this.loading = false;
      this.loadingMore = false;
      this.#clearFilterTimer();
      this.#reads.dispose();
      this.#unsubTopic?.();
      this.#unsubTopic = null;
    };
  }

  syncSavedPreferences(): void {
    if (this.#prefsRestored || this.#prefsDirty || !preferencesStore.loaded) return;
    this.#prefsRestored = true;
    const savedFilters = preferencesStore.get(PREFERENCE_KEYS.railFilters);
    const savedView = preferencesStore.get(PREFERENCE_KEYS.railView);
    let changed = false;
    if (savedFilters !== undefined) {
      this.filters = normalizeRailFilters(savedFilters);
      changed = true;
    }
    if (savedView !== undefined) {
      this.view = normalizeRailView(savedView);
      changed = true;
    }
    if (changed) this.#requery();
  }

  notifyExternalChange(): void {
    if (this.loaded) this.#requestRefresh();
  }

  setFilters(next: RailFilters): void {
    this.#prefsDirty = true;
    this.filters = normalizeRailFilters(next);
    void this.#persistPreference(PREFERENCE_KEYS.railFilters, this.filters);
    this.#requery();
  }

  clearFilters(): void {
    this.setFilters({ provider: [], status: [], location: [] });
  }

  setView(next: RailView): void {
    this.#prefsDirty = true;
    const normalized = normalizeRailView(next);
    if (isProjectDoneShelf(this.view) !== isProjectDoneShelf(normalized)) {
      this.folded = this.folded.filter((k) => k !== 'done' && k !== '+done');
    }
    this.view = normalized;
    void this.#persistPreference(PREFERENCE_KEYS.railView, this.view);
    this.#requery();
  }

  toggleFold(foldKey: string, headerSessionId: string): void {
    const wireKey = foldKey === 'done' && isProjectDoneShelf(this.view) ? '+done' : foldKey;
    if (this.folded.includes(wireKey)) {
      this.folded = this.folded.filter((k) => k !== wireKey);
    } else {
      this.folded = [...this.folded, wireKey];
    }
    this.#anchorSessionId = headerSessionId;
    void this.#startRead('top');
  }

  setFilterText(raw: string): void {
    this.filterText = raw;
    this.#clearFilterTimer();
    if (raw.trim() === '') {
      this.#requery();
      return;
    }
    this.#filterTimer = setTimeout(() => {
      this.#filterTimer = null;
      this.#requery();
    }, SESSION_RAIL_FILTER_DEBOUNCE_MS);
  }

  #clearFilterTimer(): void {
    if (this.#filterTimer !== null) {
      clearTimeout(this.#filterTimer);
      this.#filterTimer = null;
    }
  }

  clearFilterText(): void {
    if (!this.filterText) return;
    this.setFilterText('');
  }

  loadMore(): void {
    if (this.#activeRead || !this.next) return;
    void this.#startRead('more');
  }

  async mark(sessionId: string, state: SessionMarkState): Promise<void> {
    if (this.#disposed) return;
    this.rowError = null;
    try {
      await markSessionState(sessionId, state);
      if (this.#disposed) return;
      this.#requestRefresh();
    } catch (err) {
      if (this.#disposed) return;
      this.rowError = `Couldn't move session: ${err instanceof Error ? err.message : String(err)}`;
    }
  }

  setRowError(message: string): void {
    this.rowError = message;
  }

  clearRowError(): void {
    this.rowError = null;
  }

  async #persistPreference(key: string, value: unknown): Promise<void> {
    try {
      await preferencesStore.set(key, value);
    } catch {
      // Ignore background preference save errors.
    }
  }

  #requestRefresh(): void {
    if (this.#activeRead) {
      this.#again = true;
      return;
    }
    void this.#startRead('top');
  }

  #requery(): void {
    this.entries = [];
    this.next = null;
    this.ahead = 0;
    this.#anchorSessionId = null;
    void this.#startRead('top');
  }

  #buildArgs(mode: ReadMode): RailArgs {
    const trimmedFilter = this.filterText.trim();
    const isMore = mode === 'more';
    let anchorEntry: RailEntry | null = null;
    let above = 0;
    if (!isMore && this.#anchorSessionId) {
      const idx = this.entries.findIndex((e) => e.sessionId === this.#anchorSessionId);
      if (idx >= 0 && (this.ahead > 0 || this.entries.slice(0, idx).some((e) => e.kind === 'session'))) {
        anchorEntry = this.entries[idx];
        above = idx;
      }
    }
    return {
      providers: this.filters.provider,
      locations: this.filters.location,
      statuses: this.filters.status,
      groupBy: this.view.groupBy,
      sort: this.view.sort,
      dir: this.view.dir,
      folded: this.folded,
      filter: trimmedFilter.length > 0 ? trimmedFilter : null,
      after: isMore ? this.next : anchorEntry ? cursorForEntry(anchorEntry, this.view) : null,
      limit: isMore ? SESSION_RAIL_PAGE_SIZE : Math.min(SESSION_RAIL_MAX_HELD, Math.max(SESSION_RAIL_PAGE_SIZE, this.entries.length + SESSION_RAIL_PAGE_SIZE)),
      anchor: anchorEntry?.sessionId ?? null,
      above
    };
  }

  async #startRead(mode: ReadMode): Promise<void> {
    if (this.#disposed) return;
    const id = ++this.#nextReadId;
    const signal = this.#reads.next();
    this.#activeRead = { id, mode };
    this.#again = false;
    if (mode === 'more') this.loadingMore = true;
    else this.loading = true;

    try {
      const page = await fetchSessionRailPage(this.#buildArgs(mode), { signal });
      if (this.#disposed || signal.aborted || this.#activeRead?.id !== id) return;
      this.#activeRead = null;
      this.loading = false;
      this.loadingMore = false;
      this.error = null;
      this.loaded = true;
      this.totals = page.totals ?? { needs: 0 };
      this.agents = page.agents ?? [];
      if (mode === 'more') {
        const merged = [...this.entries, ...(page.sessions ?? [])];
        if (merged.length > SESSION_RAIL_MAX_HELD) {
          const drop = merged.length - SESSION_RAIL_MAX_HELD;
          this.entries = merged.slice(drop);
          this.ahead += drop;
        } else {
          this.entries = merged;
        }
        this.next = page.next ?? null;
      } else {
        this.entries = page.sessions ?? [];
        this.next = page.next ?? null;
        this.ahead = page.start ?? 0;
      }
      this.#anchorSessionId = null;
    } catch (err) {
      if (this.#disposed || signal.aborted || this.#activeRead?.id !== id) return;
      this.#activeRead = null;
      this.loading = false;
      this.loadingMore = false;
      if (!isSocketAbort(err)) {
        this.error = err instanceof Error ? err.message : String(err);
      }
    }
    if (this.#again && !this.#disposed) {
      this.#again = false;
      void this.#startRead('top');
    }
  }
}
