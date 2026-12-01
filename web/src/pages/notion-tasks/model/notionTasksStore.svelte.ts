/**
 * Reactive rune store owning the Notion Tasks panel state, `.NET` `notion/*` RPCs,
 * `notion-tasks` / `notion-settings` topic subscriptions, OAuth attempt lifecycle,
 * and AbortScope cancellation.
 */

import {
  clearNotionSettings,
  fetchNotionSettings,
  fetchNotionTaskDetailPage,
  fetchNotionTasksList,
  fetchNotionTasksView,
  isSocketAbort,
  refreshNotionTasks,
  saveNotionSettings,
  saveNotionTasksView,
  SocketCallError,
  socketConnectionStore,
  subscribeNotionSettings,
  subscribeNotionTasks,
  type NotionProjectOptionDto
} from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import type { NotionTaskOpenRequest } from '@/shared/routing';
import {
  abortNotionOAuth,
  finishNotionOAuth,
  startNotionOAuth,
  subscribeNotionOAuthCallback,
  type ActiveNotionOAuthAttempt
} from './notionOAuthModel';
import { resolveNotionOpenRequest } from './notionOpenRequest';
import {
  isNotionTokenFailure,
  mapNotionSettings,
  mapNotionTaskPage,
  notionErrorText,
  type NotionTaskRow,
  type NotionTaskSettings
} from './notionTasksModel';
import {
  normalizeTasksView,
  projectToShow,
  toWireNotionQuery
} from './notionTasksView';

export const NOTION_TASKS_PAGE_SIZE = 25;

interface PendingNotionOpen {
  request: NotionTaskOpenRequest;
  onOpenFallbackUrl: (url: string) => void;
  onHandled: (seq: number) => void;
}

export class NotionTasksStore {
  settings = $state<NotionTaskSettings | null>(null);
  tasks = $state<NotionTaskRow[]>([]);
  projects = $state<NotionProjectOptionDto[]>([]);
  statuses = $state<string[]>([]);
  priorities = $state<string[]>([]);
  filters = $state<Record<string, string[]>>({ status: [], priority: [] });
  searchDraft = $state('');
  search = $state('');
  projectFilter = $state('');
  sortBy = $state<'taskNumber' | 'title'>('taskNumber');
  sortDirection = $state<'asc' | 'desc'>('desc');
  loading = $state(true);
  refreshing = $state(false);
  saving = $state(false);
  error = $state('');
  hasMore = $state(false);
  showSetup = $state(false);
  dataSourceId = $state('');
  token = $state('');
  oauthAttempt = $state<ActiveNotionOAuthAttempt | null>(null);
  oauthClaimCode = $state('');
  selectedTask = $state<NotionTaskRow | null>(null);

  #viewRestored = false;
  #initialized = false;
  #disposed = false;
  #generation = 0;
  #readGeneration = 0;
  #lastRevision = -1;
  #sessionProjectId = '';
  #handledOpenSeq = 0;
  #pendingOpen: PendingNotionOpen | null = null;
  #readsScope = createAbortScope();
  #refreshScope = createAbortScope();
  #settingsScope = createAbortScope();
  #openRequestScope = createAbortScope();
  #unsubs: Array<() => void> = [];

  get viewRestored(): boolean {
    return this.#viewRestored;
  }

  currentViewQuery(offset = 0) {
    return toWireNotionQuery(
      {
        search: this.search,
        filters: {
          status: [...(this.filters.status ?? [])],
          priority: [...(this.filters.priority ?? [])]
        },
        projectFilter: this.projectFilter,
        sortBy: this.sortBy,
        sortDirection: this.sortDirection
      },
      { offset, limit: NOTION_TASKS_PAGE_SIZE }
    );
  }

  mount(): () => void {
    this.#disposed = false;
    this.#initialized = false;
    this.#readsScope = createAbortScope();
    this.#refreshScope = createAbortScope();
    this.#settingsScope = createAbortScope();
    this.#openRequestScope = createAbortScope();
    const owner = ++this.#generation;
    void this.initialize(owner);

    const unsubTasks = subscribeNotionTasks((event) => {
      if (this.#disposed) return;
      const item =
        event.type === 'change'
          ? event.item
          : event.type === 'state'
            ? event.items[0]?.item
            : null;
      if (!item) return;
      if (item.revision !== this.#lastRevision && this.#viewRestored) {
        this.#lastRevision = item.revision;
        void this.loadCached(this.#generation);
      }
    });

    const unsubSettings = subscribeNotionSettings((event) => {
      if (this.#disposed) return;
      const item =
        event.type === 'change'
          ? event.item
          : event.type === 'state'
            ? event.items[0]?.item
            : null;
      if (!item) return;
      const mapped = mapNotionSettings(item);
      this.settings = mapped;
      this.dataSourceId = mapped.dataSourceId;
      if (!mapped.hasToken) {
        this.showSetup = true;
      }
    });

    const unsubReconnect = socketConnectionStore.onReconnected(() => {
      if (this.#disposed) return;
      void this.initialize(++this.#generation);
    });

    const unsubOAuth = subscribeNotionOAuthCallback((payload) => {
      if (this.oauthAttempt && this.oauthAttempt.state === payload.state) {
        void this.submitOAuthClaim(payload.claimCode);
      }
    });

    this.#unsubs = [unsubTasks, unsubSettings, unsubReconnect, unsubOAuth];

    return () => {
      this.dispose();
    };
  }

  followSessionProject(nextProjectId: string): void {
    this.#sessionProjectId = nextProjectId;
    if (!this.#viewRestored) return;
    const shown = projectToShow(nextProjectId, this.projectFilter);
    if (shown === this.projectFilter) return;
    this.projectFilter = shown;
    void this.reloadCached();
  }

  async loadCached(owner: number, append = false): Promise<void> {
    const readOwner = append ? this.#readGeneration : ++this.#readGeneration;
    const signal = append ? this.#readsScope.signal : this.#readsScope.next();
    const offset = append ? this.tasks.length : 0;
    const pageDto = await fetchNotionTasksList(this.currentViewQuery(offset), {
      signal,
      key: append ? undefined : 'notion:list'
    });
    if (
      this.#disposed ||
      signal.aborted ||
      owner !== this.#generation ||
      readOwner !== this.#readGeneration
    ) {
      return;
    }
    const page = mapNotionTaskPage(pageDto);
    this.#lastRevision = page.revision;
    if (!append) {
      const kept = {
        status: page.statuses.filter((value) => this.filters.status?.includes(value)),
        priority: page.priorities.filter((value) => this.filters.priority?.includes(value))
      };
      if (
        kept.status.length !== (this.filters.status?.length ?? 0) ||
        kept.priority.length !== (this.filters.priority?.length ?? 0)
      ) {
        this.filters = kept;
        await this.loadCached(owner);
        return;
      }
      if (this.projectFilter && !page.projects.some((project) => project.id === this.projectFilter)) {
        this.projectFilter = '';
        await this.loadCached(owner);
        return;
      }
    }
    this.tasks = append ? [...this.tasks, ...page.tasks] : page.tasks;
    this.projects = page.projects;
    this.statuses = page.statuses;
    this.priorities = page.priorities;
    this.hasMore = page.hasMore;
  }

  async persistView(): Promise<void> {
    if (!this.#viewRestored || this.#disposed) return;
    const query = toWireNotionQuery({
      search: this.searchDraft.trim(),
      filters: {
        status: [...(this.filters.status ?? [])],
        priority: [...(this.filters.priority ?? [])]
      },
      projectFilter: this.projectFilter,
      sortBy: this.sortBy,
      sortDirection: this.sortDirection
    });
    try {
      await saveNotionTasksView(query, { key: 'notion:saveView' });
    } catch {
      // Best-effort view persistence; list remains usable.
    }
  }

  async reloadCached(): Promise<void> {
    void this.persistView();
    const owner = this.#generation;
    this.loading = true;
    this.error = '';
    try {
      await this.loadCached(owner);
    } catch (cause) {
      if (!this.#disposed && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
      }
    } finally {
      if (!this.#disposed && owner === this.#generation) this.loading = false;
    }
  }

  async refresh(owner = this.#generation): Promise<void> {
    if (!this.settings?.hasToken) return;
    const signal = this.#refreshScope.next();
    this.refreshing = true;
    this.error = '';
    try {
      await refreshNotionTasks(this.settings.generation, { signal, key: 'notion:refresh' });
      if (this.#disposed || signal.aborted || owner !== this.#generation) return;
      await this.loadCached(owner);
    } catch (cause) {
      if (!this.#disposed && !signal.aborted && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
        if (cause instanceof SocketCallError && isNotionTokenFailure(cause.code)) {
          this.showSetup = true;
        }
      }
    } finally {
      if (!this.#disposed && owner === this.#generation) this.refreshing = false;
    }
  }

  async initialize(owner: number): Promise<void> {
    const signal = this.#settingsScope.next();
    this.loading = true;
    this.error = '';
    try {
      const [savedViewDto, settingsDto] = await Promise.all([
        fetchNotionTasksView({ signal, key: 'notion:view' }),
        fetchNotionSettings({ signal, key: 'notion:settings' })
      ]);
      if (this.#disposed || signal.aborted || owner !== this.#generation) return;
      const saved = normalizeTasksView(savedViewDto);
      if (saved) {
        this.filters = saved.filters;
        this.searchDraft = this.search = saved.search;
        this.projectFilter = projectToShow(this.#sessionProjectId, saved.projectFilter);
        this.sortBy = saved.sortBy;
        this.sortDirection = saved.sortDirection;
      }
      this.#viewRestored = true;
      this.settings = mapNotionSettings(settingsDto);
      this.dataSourceId = this.settings.dataSourceId;
      this.showSetup = !this.settings.dataSourceId || !this.settings.hasToken;
      await this.loadCached(owner);
      if (this.#disposed || signal.aborted || owner !== this.#generation) return;
      this.#initialized = true;
      this.#flushPendingOpen();
      if (!this.showSetup) {
        await this.refresh(owner);
      }
    } catch (cause) {
      if (!this.#disposed && !signal.aborted && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
      }
    } finally {
      if (!this.#disposed && owner === this.#generation) {
        this.loading = false;
        if (!this.#initialized) {
          this.#initialized = true;
          this.#flushPendingOpen();
        }
      }
    }
  }

  openTaskRequest(
    request: NotionTaskOpenRequest,
    callbacks: { onOpenFallbackUrl: (url: string) => void; onHandled: (seq: number) => void }
  ): void {
    if (this.#disposed || request.seq <= this.#handledOpenSeq) return;
    this.#pendingOpen = { request, ...callbacks };
    if (this.#initialized) {
      this.#flushPendingOpen();
    }
  }

  #flushPendingOpen(): void {
    const pending = this.#pendingOpen;
    if (!pending || this.#disposed) return;
    this.#pendingOpen = null;
    void this.#handleOpenRequest(pending);
  }

  async #handleOpenRequest(pending: PendingNotionOpen): Promise<void> {
    const { request, onOpenFallbackUrl, onHandled } = pending;
    if (this.#disposed || request.seq <= this.#handledOpenSeq) return;
    this.#handledOpenSeq = request.seq;
    const owner = this.#generation;
    const signal = this.#openRequestScope.next();
    try {
      const resolution = await resolveNotionOpenRequest(
        request,
        { tasks: this.tasks, settings: this.settings },
        {
          searchTasks: async (query, searchSignal) => {
            const pageDto = await fetchNotionTasksList(
              toWireNotionQuery(
                {
                  search: query,
                  filters: { status: [], priority: [] },
                  projectFilter: '',
                  sortBy: 'taskNumber',
                  sortDirection: 'desc'
                },
                { offset: 0, limit: NOTION_TASKS_PAGE_SIZE }
              ),
              { signal: searchSignal, key: 'notion:open-search' }
            );
            return mapNotionTaskPage(pageDto).tasks;
          },
          fetchDetailPage: (source, detailSignal) =>
            fetchNotionTaskDetailPage(
              { source },
              { signal: detailSignal, key: `notion:open-detail:${source.pageId}` }
            )
        },
        signal
      );
      if (this.#disposed || signal.aborted || owner !== this.#generation) return;
      if (resolution.kind === 'open-task') {
        this.error = '';
        this.showSetup = false;
        this.selectedTask = resolution.task;
      } else if (resolution.kind === 'open-browser') {
        onOpenFallbackUrl(resolution.url);
      } else if (resolution.kind === 'filter-search') {
        this.selectedTask = null;
        this.projectFilter = '';
        this.filters = { status: [], priority: [] };
        this.searchDraft = this.search = resolution.query;
        void this.reloadCached();
      } else if (resolution.kind === 'show-setup') {
        this.selectedTask = null;
        this.showSetup = true;
      } else if (resolution.kind === 'error') {
        this.error = notionErrorText(resolution.cause);
      }
      onHandled(request.seq);
    } catch (cause) {
      if (!this.#disposed && !signal.aborted && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
        onHandled(request.seq);
      }
    }
  }

  async saveSetup(): Promise<void> {
    const owner = this.#generation;
    const signal = this.#settingsScope.next();
    this.saving = true;
    this.error = '';
    try {
      const dto = await saveNotionSettings(
        { dataSourceId: this.dataSourceId.trim() || null, token: this.token.trim() || null },
        { signal }
      );
      if (this.#disposed || signal.aborted || owner !== this.#generation) return;
      this.settings = mapNotionSettings(dto);
      this.dataSourceId = this.settings.dataSourceId;
      this.token = '';
      this.showSetup = false;
      await this.refresh(owner);
    } catch (cause) {
      if (!this.#disposed && !signal.aborted && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
      }
    } finally {
      if (!this.#disposed && owner === this.#generation) this.saving = false;
    }
  }

  async connectWorkspace(): Promise<void> {
    const owner = this.#generation;
    const signal = this.#settingsScope.next();
    this.saving = true;
    this.error = '';
    try {
      await abortNotionOAuth(this.oauthAttempt);
      this.oauthAttempt = await startNotionOAuth(signal);
      this.oauthClaimCode = '';
    } catch (cause) {
      if (!this.#disposed && !signal.aborted && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
      }
    } finally {
      if (!this.#disposed && owner === this.#generation) this.saving = false;
    }
  }

  async submitOAuthClaim(codeOverride?: string): Promise<void> {
    const active = this.oauthAttempt;
    if (!active) return;
    const owner = this.#generation;
    const signal = this.#settingsScope.next();
    this.saving = true;
    this.error = '';
    try {
      this.settings = await finishNotionOAuth(active, codeOverride ?? this.oauthClaimCode, signal);
      if (this.#disposed || signal.aborted || owner !== this.#generation) return;
      this.oauthAttempt = null;
      this.oauthClaimCode = '';
      this.dataSourceId = this.settings.dataSourceId;
      this.showSetup = false;
      await this.refresh(owner);
    } catch (cause) {
      if (!this.#disposed && !signal.aborted && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
      }
    } finally {
      if (!this.#disposed && owner === this.#generation) this.saving = false;
    }
  }

  async cancelOAuthAttempt(): Promise<void> {
    const active = this.oauthAttempt;
    this.oauthAttempt = null;
    this.oauthClaimCode = '';
    await abortNotionOAuth(active);
  }

  async disconnect(): Promise<void> {
    const owner = this.#generation;
    const signal = this.#settingsScope.next();
    this.saving = true;
    this.error = '';
    try {
      await abortNotionOAuth(this.oauthAttempt);
      this.oauthAttempt = null;
      this.oauthClaimCode = '';
      const dto = await clearNotionSettings({ signal });
      if (this.#disposed || signal.aborted || owner !== this.#generation) return;
      this.settings = mapNotionSettings(dto);
      this.dataSourceId = '';
      this.token = '';
      this.tasks = [];
      this.projects = [];
      this.statuses = [];
      this.priorities = [];
      this.hasMore = false;
      this.showSetup = true;
    } catch (cause) {
      if (!this.#disposed && !signal.aborted && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
      }
    } finally {
      if (!this.#disposed && owner === this.#generation) this.saving = false;
    }
  }

  async loadMore(): Promise<void> {
    if (this.loading || !this.hasMore) return;
    const owner = this.#generation;
    this.loading = true;
    try {
      await this.loadCached(owner, true);
    } catch (cause) {
      if (!this.#disposed && owner === this.#generation && !isSocketAbort(cause)) {
        this.error = notionErrorText(cause);
      }
    } finally {
      if (!this.#disposed && owner === this.#generation) this.loading = false;
    }
  }

  dispose(): void {
    void this.persistView();
    this.#disposed = true;
    for (const unsub of this.#unsubs) unsub();
    this.#unsubs = [];
    void abortNotionOAuth(this.oauthAttempt);
    this.oauthAttempt = null;
    this.#readsScope.dispose();
    this.#refreshScope.dispose();
    this.#settingsScope.dispose();
    this.#openRequestScope.dispose();
    this.#pendingOpen = null;
    this.#initialized = false;
    this.#generation += 1;
    this.#readGeneration += 1;
    this.tasks = [];
    this.projects = [];
    this.statuses = [];
    this.priorities = [];
    this.token = '';
    this.selectedTask = null;
  }
}
