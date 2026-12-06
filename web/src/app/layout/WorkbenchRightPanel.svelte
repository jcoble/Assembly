<script lang="ts">
  import {
    Bot,
    Ellipsis,
    FileText,
    Gauge,
    GitBranch,
    GitFork,
    History,
    ListTodo,
    PlayCircle,
    Terminal,
    X
  } from '@lucide/svelte';
  import { untrack } from 'svelte';
  import { agentCwdStore, sessionSelectionStore } from '@/entities/session';
  import { WorkspaceTargetStrip } from '@/features/other-project-picker';
  import { isCodeEditorPathDirty } from '@/pages/code-editor';
  import { FileExplorerPage } from '@/pages/file-explorer';
  import { NotionTasksPage } from '@/pages/notion-tasks';
  import { agentMailFilterStore } from '@/features/agent-mail';
  import { AgentsPage } from '@/pages/agents';
  import { ProjectActionShortcuts, ProjectActionsPage } from '@/pages/project-actions';
  import { SessionContextPage } from '@/pages/session-context';
  import { SessionHistoryPage } from '@/pages/session-history';
  import { SourceControlPage } from '@/pages/source-control';
  import { TerminalPage } from '@/pages/terminal';
  import {
    listWorkflowOwnerInboxSteps,
    WorkflowOwnerInbox,
    WorkflowRunsDrawer
  } from '@/pages/workflows';
  import { WorktreesPage } from '@/pages/worktrees';
  import { engineStreamStore } from '@/shared/api';
  import { hasNativeHostIpc, openNativeNewSession } from '@/shared/native-host';
  import {
    RIGHT_CORE_TABS,
    RIGHT_OVERFLOW_TABS,
    workbenchNavigationStore,
    type RightCoreTabId,
    type RightOverflowTabId
  } from '@/shared/routing';

  let overflowOpen = $state(false);

  const inboxWaitingStepCount = $derived.by(() => {
    void engineStreamStore.revision;
    return listWorkflowOwnerInboxSteps().length;
  });

  function showRunMessages(runId: string, label: string, runMachine: string | null = null): void {
    agentMailFilterStore.setRunFilter(runId, label, runMachine);
    workbenchNavigationStore.openFullFrame('agent-mail');
  }

  const coreMeta: Record<RightCoreTabId, { label: string; icon: typeof FileText }> = {
    'file-explorer': { label: 'Files', icon: FileText },
    'source-control': { label: 'Git', icon: GitBranch },
    agents: { label: 'Agents', icon: Bot },
    'notion-tasks': { label: 'Tasks', icon: ListTodo }
  };

  const overflowMeta: Record<RightOverflowTabId, { label: string; icon: typeof GitFork }> = {
    worktrees: { label: 'Worktrees', icon: GitFork },
    terminal: { label: 'Terminal', icon: Terminal },
    'project-actions': { label: 'Run', icon: PlayCircle },
    'session-context': { label: 'Context', icon: Gauge },
    'session-history': { label: 'History', icon: History }
  };

  const isOverflowActive = $derived(
    (RIGHT_OVERFLOW_TABS as readonly string[]).includes(workbenchNavigationStore.activeRightTab)
  );

  const panelVisible = $derived(
    workbenchNavigationStore.rightPanelOpen &&
      workbenchNavigationStore.fullFrameScreen !== 'settings'
  );

  const isNativeFilesHost = $derived(
    workbenchNavigationStore.activeRightTab === 'file-explorer' && hasNativeHostIpc()
  );

  const showWorkspaceTargetStrip = $derived(
    workbenchNavigationStore.activeRightTab === 'file-explorer' ||
      workbenchNavigationStore.activeRightTab === 'source-control' ||
      workbenchNavigationStore.activeRightTab === 'worktrees' ||
      workbenchNavigationStore.activeRightTab === 'terminal'
  );

  $effect(() =>
    untrack(() => {
      const stopAgentCwd = agentCwdStore.acquire();
      return () => {
        stopAgentCwd();
      };
    })
  );

  $effect(() => {
    const selectedId = sessionSelectionStore.selectedId;
    untrack(() => {
      agentCwdStore.syncActiveSession(selectedId);
    });
  });

  function handleNewSessionFromStrip(projectId: string, folder: string, _machine: string): void {
    openNativeNewSession(projectId, folder);
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (overflowOpen && event.key === 'Escape') {
      event.stopPropagation();
      overflowOpen = false;
    }
  }}
/>

<ProjectActionShortcuts />

<aside class="right-panel card-panel">
  <!-- 4 hanging icon tabs (Files, Git, Agents, Tasks) + `...` overflow + `×` close (matches old app 1:1) -->
  <div class="right-header">
    <div class="core-tabs">
      {#each RIGHT_CORE_TABS as tabId (tabId)}
        {@const meta = coreMeta[tabId]}
        {@const Icon = meta.icon}
        <button
          type="button"
          class="tab-icon"
          class:active={workbenchNavigationStore.activeRightTab === tabId}
          title={meta.label}
          onclick={() => {
            overflowOpen = false;
            workbenchNavigationStore.selectRightTab(tabId);
          }}
        >
          <Icon size={14} />
        </button>
      {/each}
    </div>

    <div class="right-actions">
      <div class="menu-anchor">
        <button
          type="button"
          class="action-icon"
          class:active={overflowOpen || isOverflowActive}
          title="More panels"
          onclick={() => (overflowOpen = !overflowOpen)}
        >
          <Ellipsis size={15} />
        </button>

        {#if overflowOpen}
          <div
            class="dismiss-backdrop"
            data-occludes-chat
            aria-hidden="true"
            onpointerdown={(event) => {
              event.stopPropagation();
              overflowOpen = false;
            }}
          ></div>
          <div class="dropdown glass-popover" role="menu" data-occludes-chat>
            {#each RIGHT_OVERFLOW_TABS as tabId (tabId)}
              {@const meta = overflowMeta[tabId]}
              {@const Icon = meta.icon}
              <button
                type="button"
                class="menu-item"
                class:selected={workbenchNavigationStore.activeRightTab === tabId}
                onclick={() => {
                  overflowOpen = false;
                  workbenchNavigationStore.selectRightTab(tabId);
                }}
              >
                <Icon size={14} />
                <span>{meta.label}</span>
              </button>
            {/each}
          </div>
        {/if}
      </div>

      <button
        type="button"
        class="action-icon"
        title="Close right panel"
        onclick={() => workbenchNavigationStore.closeRightPanel()}
      >
        <X size={14} />
      </button>
    </div>
  </div>

  {#if showWorkspaceTargetStrip}
    <WorkspaceTargetStrip
      activeTab={workbenchNavigationStore.activeRightTab}
      onNewSessionHere={handleNewSessionFromStrip}
    />
  {/if}

  <div class="right-body" class:native-files-host={isNativeFilesHost}>
    {#if workbenchNavigationStore.activeRightTab === 'file-explorer'}
      <FileExplorerPage
        visible={panelVisible}
        isPathDirty={isCodeEditorPathDirty}
      />
    {:else if workbenchNavigationStore.activeRightTab === 'source-control'}
      <SourceControlPage visible={panelVisible} />
    {:else if workbenchNavigationStore.activeRightTab === 'notion-tasks'}
      <NotionTasksPage />
    {:else if workbenchNavigationStore.activeRightTab === 'agents'}
      <AgentsPage
        visible={panelVisible}
        {inboxWaitingStepCount}
        onShowRunMessages={showRunMessages}
        onOpenWorkflows={() => workbenchNavigationStore.openFullFrame('workflows')}
      >
        {#snippet workflowsTab(ctx)}
          <WorkflowRunsDrawer
            visible={ctx.visible}
            root={ctx.root}
            machine={ctx.machine}
            onShowMessages={ctx.onShowRunMessages}
          />
        {/snippet}
        {#snippet inboxTab(ctx)}
          <WorkflowOwnerInbox
            visible={ctx.visible}
            sessions={ctx.sessions}
            onStepCountChange={ctx.onStepCountChange}
          />
        {/snippet}
      </AgentsPage>
    {:else if workbenchNavigationStore.activeRightTab === 'worktrees'}
      <WorktreesPage />
    {:else if workbenchNavigationStore.activeRightTab === 'terminal'}
      <TerminalPage />
    {:else if workbenchNavigationStore.activeRightTab === 'project-actions'}
      <ProjectActionsPage />
    {:else if workbenchNavigationStore.activeRightTab === 'session-context'}
      <SessionContextPage visible={panelVisible} />
    {:else if workbenchNavigationStore.activeRightTab === 'session-history'}
      <SessionHistoryPage visible={panelVisible} />
    {:else}
      <div class="empty-hint">
        <strong>{workbenchNavigationStore.activeRightTab}</strong>
        — Wave 1/2 lane mounts here (1:1 port of old app).
      </div>
    {/if}
  </div>
</aside>

<style>
  .right-panel {
    display: flex;
    flex-direction: column;
    width: 100%;
    height: 100%;
    background: transparent;
    border-radius: var(--radius-md);
    overflow: hidden;
    min-height: 0;
  }

  .right-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    height: 38px;
    padding: 0 8px;
    background: var(--color-surface);
    border-bottom: 1px solid var(--color-border);
    flex-shrink: 0;
  }

  .core-tabs {
    display: inline-flex;
    align-items: center;
    gap: 2px;
    padding: 2px;
    border-radius: 8px;
    background: rgba(255, 255, 255, 0.03);
  }

  .tab-icon,
  .action-icon {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 26px;
    height: 26px;
    border: none;
    border-radius: 6px;
    background: transparent;
    color: var(--color-text-2);
    cursor: pointer;
  }

  .tab-icon:hover,
  .action-icon:hover {
    background: var(--color-hover);
    color: var(--color-text);
  }

  .tab-icon.active,
  .action-icon.active {
    background: var(--color-selected);
    color: var(--color-text);
  }

  .right-actions {
    display: flex;
    align-items: center;
    gap: 2px;
  }

  .menu-anchor {
    position: relative;
  }

  .dropdown {
    position: absolute;
    top: calc(100% + 6px);
    right: 0;
    min-width: 170px;
    padding: 5px;
    border-radius: var(--radius-md);
    z-index: 90;
    display: flex;
    flex-direction: column;
    gap: 2px;
  }

  .menu-item {
    display: flex;
    align-items: center;
    gap: 9px;
    width: 100%;
    padding: 7px 10px;
    border: none;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text);
    font-size: 12.5px;
    cursor: pointer;
    text-align: left;
  }

  .menu-item:hover,
  .menu-item.selected {
    background: var(--color-selected);
  }

  .right-body {
    flex: 1;
    min-height: 0;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }

  .right-body:not(.native-files-host) {
    background: var(--color-surface);
  }

  .right-body.native-files-host {
    background: transparent;
  }

  .empty-hint {
    padding: 12px;
    color: var(--color-text-3);
    font-size: 12px;
    text-transform: capitalize;
  }
</style>
