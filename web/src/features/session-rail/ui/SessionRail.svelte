<script lang="ts">
  /**
   * Left Sessions Rail — 1:1 port of the old SvelteKit app's rail backed by `.NET` `sessions/rail`.
   * Renders SQL-ordered sections, project groups, nested child rows, filters, view options,
   * infinite pagination, right-click context menu, and local+remote session switching.
   */
  import { untrack } from 'svelte';
  import { ChevronDown, ChevronRight, X } from '@lucide/svelte';
  import {
    connectMachine,
    engineStreamStore,
    socketConnectionStore
  } from '@/shared/api';
  import { machineChipLabel, machineDirectoryStore } from '@/entities/machine';
  import { preferencesStore } from '@/shared/config';
  import { sessionSelectionStore } from '@/entities/session';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { openNativeNewSession } from '@/shared/native-host';
  import { projectInitials, projectLabel, projectSetupRequestStore } from '@/entities/project';
  import {
    deleteSession,
    fetchResumeCommand,
    moveSessionToProject,
    renameSession,
    setMainOrchestrator,
    setSessionPinned
  } from '../api/sessionRailSocket';
  import { sessionDeepLink } from '../model/sessionRailListItems';
  import type { SessionRowMenuAction } from '../model/sessionRowMenu';
  import SessionRailFilters from './SessionRailFilters.svelte';
  import SessionRailHeader from './SessionRailHeader.svelte';
  import SessionRailContextMenu from './SessionRailContextMenu.svelte';
  import SessionRailEmptyCard from './SessionRailEmptyCard.svelte';
  import SessionRailRow from './SessionRailRow.svelte';
  import { SessionRailStore } from '../model/sessionRailStore.svelte';
  import { hasActiveFilters, type RailEntry } from '../model/sessionRailView';

  const rail = new SessionRailStore();

  let searchOpen = $state(false);
  let connectingMachine = $state<string | null>(null);
  let contextMenu = $state<{ entry: RailEntry; x: number; y: number } | null>(null);
  let renamingSessionId = $state<string | null>(null);

  $effect(() =>
    untrack(() => {
      const stopRail = rail.start();
      return () => {
        stopRail();
      };
    })
  );

  // Restore persisted `rail.filters` + `rail.view` as soon as backend preferences arrive.
  $effect(() => {
    if (preferencesStore.loaded) {
      untrack(() => rail.syncSavedPreferences());
    }
  });

  // Re-query rail whenever live Engine state advances (e.g. `needs_me` / `runs`).
  $effect(() => {
    const rev = engineStreamStore.revision;
    if (rev > 0) {
      untrack(() => rail.notifyExternalChange());
    }
  });

  // Re-query rail whenever remote machine connectivity changes (connect / disconnect / remove).
  const machinePresenceKey = $derived(
    machineDirectoryStore.list
      .map((m) => `${m.name ?? 'local'}:${m.reachable ?? m.connected ?? false}`)
      .join('|')
  );
  let lastMachinePresenceKey = '';
  $effect(() => {
    const key = machinePresenceKey;
    if (key && key !== lastMachinePresenceKey) {
      lastMachinePresenceKey = key;
      untrack(() => rail.notifyExternalChange());
    }
  });

  const offlineMachines = $derived.by(() => {
    const set = new Set<string>();
    for (const m of machineDirectoryStore.list) {
      if (m.local) continue;
      if (
        m.reachable === false ||
        m.connected === false ||
        m.status === 'offline' ||
        m.status === 'disconnected'
      ) {
        set.add(m.name);
      }
    }
    return set;
  });

  function isEntryOffline(entry: RailEntry): boolean {
    return Boolean(entry.machine && offlineMachines.has(entry.machine));
  }

  function handleSelect(entry: RailEntry): void {
    rail.clearRowError();
    sessionSelectionStore.clearOpenError();
    sessionSelectionStore.select(entry.sessionId, entry.machine ?? null, entry.title ?? entry.group ?? null);
    workbenchNavigationStore.openFullFrame(null);
    if (searchOpen && rail.filterText) {
      rail.clearFilterText();
      searchOpen = false;
    }
  }

  async function copyToClipboard(text: string): Promise<void> {
    try {
      await navigator.clipboard?.writeText(text);
    } catch {
      // Ignore clipboard permission errors.
    }
  }

  async function runMenuAction(entry: RailEntry, action: SessionRowMenuAction): Promise<void> {
    rail.clearRowError();
    try {
      switch (action) {
        case 'mark-done':
        case 'unsettle':
          await rail.mark(entry.sessionId, 'done');
          return;
        case 'reopen':
          await rail.mark(entry.sessionId, 'working');
          return;
        case 'archive':
          await rail.mark(entry.sessionId, 'settled');
          return;
        case 'copy-deeplink':
          copyToClipboard(sessionDeepLink(entry.sessionId, entry.machine));
          return;
        case 'copy-session-id':
          copyToClipboard(entry.sessionId);
          return;
        case 'copy-resume-command': {
          const cached = entry.resumeCommand?.trim();
          const command = cached || (await fetchResumeCommand(entry.sessionId)).command?.trim() || '';
          if (command) {
            await copyToClipboard(command);
          } else {
            rail.setRowError('This session has no resume command yet.');
          }
          return;
        }
        case 'copy-worktree-path':
          if (entry.worktree) copyToClipboard(entry.worktree);
          return;
        case 'open-in-editor':
          handleSelect(entry);
          workbenchNavigationStore.selectRightTab('file-explorer');
          return;
        case 'open-source-control':
          handleSelect(entry);
          workbenchNavigationStore.selectRightTab('source-control');
          return;
        case 'rename':
          renamingSessionId = entry.sessionId;
          return;
        case 'pin':
          await setSessionPinned(entry.sessionId, true);
          rail.notifyExternalChange();
          return;
        case 'unpin':
          await setSessionPinned(entry.sessionId, false);
          rail.notifyExternalChange();
          return;
        case 'mark-orchestrator':
          await setMainOrchestrator(entry.sessionId, true);
          rail.notifyExternalChange();
          return;
        case 'unmark-orchestrator':
          await setMainOrchestrator(entry.sessionId, false);
          rail.notifyExternalChange();
          return;
        case 'delete':
          await deleteSession(entry.sessionId);
          rail.notifyExternalChange();
          return;
        case 'move-to-project':
        case 'continue-in-new-session':
        case 'reveal-in-finder':
          return;
      }
    } catch (err) {
      rail.setRowError(err instanceof Error ? err.message : String(err));
    }
  }

  async function finishRename(entry: RailEntry, nextTitle: string | null): Promise<void> {
    if (renamingSessionId === entry.sessionId) renamingSessionId = null;
    if (!nextTitle) return;
    rail.clearRowError();
    try {
      await renameSession(entry.sessionId, nextTitle);
      rail.notifyExternalChange();
    } catch (err) {
      rail.setRowError(err instanceof Error ? err.message : String(err));
    }
  }

  async function handleMoveToProject(entry: RailEntry, projectId: string): Promise<void> {
    rail.clearRowError();
    try {
      await moveSessionToProject(entry.sessionId, projectId);
      rail.notifyExternalChange();
    } catch (err) {
      rail.setRowError(err instanceof Error ? err.message : String(err));
    }
  }

  async function handleConnectMachine(machine: string): Promise<void> {
    if (connectingMachine === machine) return;
    rail.clearRowError();
    connectingMachine = machine;
    try {
      await connectMachine(machine);
    } catch (err) {
      rail.setRowError(
        `Couldn't connect ${machine}: ${err instanceof Error ? err.message : String(err)}`
      );
    } finally {
      if (connectingMachine === machine) connectingMachine = null;
    }
  }

  function handleNewSession(): void {
    workbenchNavigationStore.openFullFrame(null);
    if (workbenchNavigationStore.secondaryExpanded) {
      workbenchNavigationStore.toggleSecondaryExpanded();
    }
    openNativeNewSession();
  }

  function handleNewProject(): void {
    projectSetupRequestStore.openSetup({ source: 'rail' });
  }

  function handleScroll(event: Event): void {
    const el = event.currentTarget as HTMLElement;
    const remaining = el.scrollHeight - el.scrollTop - el.clientHeight;
    if (remaining < 180 && rail.hasMore && !rail.loadingMore) {
      rail.loadMore();
    }
  }
</script>

<div
  class="sessions-rail"
  role="region"
  aria-label="Sessions"
  oncontextmenu={(event) => event.preventDefault()}
>
  <SessionRailHeader
    view={rail.view}
    filterText={rail.filterText}
    {searchOpen}
    onToggleSearch={() => {
      if (searchOpen && !rail.filterText) {
        searchOpen = false;
      } else {
        searchOpen = true;
      }
    }}
    onFilterChange={(text) => rail.setFilterText(text)}
    onCloseSearch={() => {
      rail.clearFilterText();
      searchOpen = false;
    }}
    onViewChange={(view) => rail.setView(view)}
    onNewSession={handleNewSession}
    onNewProject={handleNewProject}
  />

  <SessionRailFilters
    agents={rail.agents}
    filters={rail.filters}
    onChange={(filters) => rail.setFilters(filters)}
  />

  {#if rail.error || rail.rowError || sessionSelectionStore.lastOpenError}
    <div class="rail-error" role="alert">
      <span class="error-text">{rail.rowError ?? sessionSelectionStore.lastOpenError ?? rail.error}</span>
      {#if rail.rowError || sessionSelectionStore.lastOpenError}
        <button
          type="button"
          class="dismiss-btn"
          onclick={() => {
            rail.clearRowError();
            sessionSelectionStore.clearOpenError();
          }}
        >
          <X size={12} />
        </button>
      {/if}
    </div>
  {/if}

  <div class="rail-scroll" onscroll={handleScroll}>
    {#if !rail.loaded && socketConnectionStore.status !== 'connected'}
      <div class="empty-state">Connecting to .NET backend...</div>
    {:else if !rail.loaded && rail.loading}
      <div class="empty-state">Loading sessions...</div>
    {:else if rail.listItems.length === 0}
      {#if rail.filterText || hasActiveFilters(rail.filters)}
        <div class="empty-state">No matching sessions.</div>
      {:else}
        <SessionRailEmptyCard railAgentsCount={rail.agents.length} onNewSession={handleNewSession} />
      {/if}
    {:else}
      {#each rail.listItems as item (item.key)}
        {#if item.kind === 'section'}
          <button
            type="button"
            class="section-header"
            class:needs={item.foldKey === 'needs'}
            onclick={() => rail.toggleFold(item.foldKey, item.key)}
          >
            {#if item.folded}
              <ChevronRight size={12} />
            {:else}
              <ChevronDown size={12} />
            {/if}
            <span class="section-label">{item.label}</span>
            <span class="header-count">{item.count}</span>
          </button>
        {:else if item.kind === 'project'}
          {@const initials = projectInitials(item.label)}
          <button
            type="button"
            class="project-header"
            class:nested={rail.view.groupBy.status && rail.view.groupBy.project}
            onclick={() => rail.toggleFold(item.foldKey, item.key)}
          >
            {#if item.folded}
              <ChevronRight size={12} />
            {:else}
              <ChevronDown size={12} />
            {/if}
            {#if initials}
              <span class="proj-initials">{initials}</span>
            {/if}
            <span class="project-label">{projectLabel(item.label)}</span>
            {#if item.machines.length > 0}
              {@const uniqueMachines = [...new Set(item.machines)]}
              {#each uniqueMachines.slice(0, 2) as machine (machine)}
                <span class="machine-chip">{machineChipLabel(machine)}</span>
              {/each}
              {#if uniqueMachines.length > 2}
                <span class="machine-chip">+{uniqueMachines.length - 2}</span>
              {/if}
            {/if}
            <span class="header-count">{item.count}</span>
          </button>
        {:else}
          <SessionRailRow
            entry={item.entry}
            selected={sessionSelectionStore.selectedId === item.entry.sessionId}
            offline={isEntryOffline(item.entry)}
            connecting={Boolean(item.entry.machine && connectingMachine === item.entry.machine)}
            renaming={renamingSessionId === item.entry.sessionId}
            onSelect={(entry) => handleSelect(entry)}
            onConnect={(machine) => void handleConnectMachine(machine)}
            onContextMenu={(entry, event) =>
              (contextMenu = { entry, x: event.clientX, y: event.clientY })}
            onRename={(title) => void finishRename(item.entry, title)}
          />
        {/if}
      {/each}

      {#if rail.hasMore}
        <button
          type="button"
          class="load-more"
          disabled={rail.loadingMore}
          onclick={() => rail.loadMore()}
        >
          {rail.loadingMore ? 'Loading more...' : 'Load older sessions'}
        </button>
      {/if}
    {/if}
  </div>
</div>

{#if contextMenu}
  <SessionRailContextMenu
    entry={contextMenu.entry}
    x={contextMenu.x}
    y={contextMenu.y}
    onAction={(entry, action) => void runMenuAction(entry, action)}
    onMoveToProject={handleMoveToProject}
    onClose={() => (contextMenu = null)}
  />
{/if}

<style>
  .sessions-rail {
    display: flex;
    flex-direction: column;
    height: 100%;
    min-height: 0;
    user-select: none;
  }

  .rail-error {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 6px;
    margin: 0 10px 6px;
    padding: 6px 8px;
    border-radius: var(--radius-sm);
    background: var(--color-bad-bg);
    border: 1px solid rgba(255, 109, 145, 0.32);
    color: var(--color-bad);
    font-size: 11.5px;
    flex-shrink: 0;
  }

  .error-text {
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .dismiss-btn {
    border: none;
    background: transparent;
    color: inherit;
    cursor: pointer;
    padding: 2px;
    display: inline-flex;
  }

  .rail-scroll {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    padding: 2px 6px 10px;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .section-header {
    display: flex;
    align-items: center;
    gap: 5px;
    width: 100%;
    padding: 7px 6px 4px;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text-3);
    font-size: calc(var(--app-font-size, 13px) * 0.81);
    font-weight: 700;
    letter-spacing: 0.05em;
    text-transform: uppercase;
    cursor: pointer;
    text-align: left;
  }

  .section-header:not(:first-child) {
    margin-top: 10px;
  }

  .section-header:hover {
    color: var(--color-text-2);
  }

  .section-header.needs {
    color: var(--color-attention);
  }

  .section-label {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .project-header {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 7px 6px 4px;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text-2);
    font-size: calc(var(--app-font-size, 13px) * 0.92);
    font-weight: 600;
    cursor: pointer;
    text-align: left;
  }

  .project-header:not(:first-child) {
    margin-top: 8px;
  }

  .section-header + .project-header {
    margin-top: 2px;
  }

  .project-header.nested {
    padding-left: 16px;
  }

  .project-header:hover {
    color: var(--color-text);
  }

  .proj-initials {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    font-size: 10px;
    font-weight: 700;
    color: var(--color-text-3);
    letter-spacing: 0.02em;
    flex-shrink: 0;
  }

  .project-label {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .machine-chip {
    flex-shrink: 0;
    padding: 1px 6px;
    border-radius: 5px;
    background: rgba(255, 255, 255, 0.07);
    color: var(--color-text-2);
    font-size: 10px;
    font-weight: 500;
  }

  .header-count {
    margin-left: auto;
    flex-shrink: 0;
    font-size: calc(var(--app-font-size, 13px) * 0.85);
    font-weight: 500;
    color: var(--color-text-3);
    font-variant-numeric: tabular-nums;
  }

  .empty-state {
    padding: 16px 10px;
    color: var(--color-text-3);
    font-size: calc(var(--app-font-size, 13px) * 0.92);
  }

  .load-more {
    margin: 8px 6px 4px;
    height: 28px;
    border-radius: var(--radius-sm);
    border: 1px solid var(--color-border);
    background: var(--color-elevated);
    color: var(--color-text-2);
    font-size: 11.5px;
    cursor: pointer;
  }

  .load-more:hover:not(:disabled) {
    background: var(--color-selected);
    color: var(--color-text);
  }

  .load-more:disabled {
    opacity: 0.6;
    cursor: default;
  }
</style>
