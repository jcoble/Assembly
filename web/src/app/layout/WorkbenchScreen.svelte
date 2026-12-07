<script lang="ts">
  import { onDestroy, tick, untrack } from 'svelte';
  import { Check, X } from '@lucide/svelte';
  import { connectedRemoteMachineNames, machineDirectoryStore } from '@/entities/machine';
  import {
    projectDirectoryStore,
    projectSetupRequestStore,
    type ProjectSetupCreated,
    type ProjectSetupRequest
  } from '@/entities/project';
  import { providerOpsStore } from '@/entities/provider';
  import {
    sessionDirectoryStore,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import { workflowRunStore } from '@/entities/workflow-run';
  import { createSessionOverrideInvalidator } from '@/features/other-project-picker';
  import { ProjectSetupDialog } from '@/features/project-setup';
  import {
    ProviderSignInModal,
    UsProxyPromptModal,
    providerSignInModalStore
  } from '@/features/provider-auth';
  import {
    AddMachineModal,
    RemoteConnections,
    addMachineModalStore
  } from '@/features/remote-connections';
  import { SessionRail } from '@/features/session-rail';
  import { CodeEditorPage } from '@/pages/code-editor';
  import { AgentMailPage } from '@/pages/agent-mail';
  import { BuildBoardPage } from '@/pages/build-board';
  import { GitChangesPage } from '@/pages/git-changes';
  import { GitHistoryPage } from '@/pages/git-history';
  import { ProblemsPage } from '@/pages/problems';
  import { ProjectsPage } from '@/pages/projects';
  import { PullRequestsPage } from '@/pages/pull-requests';
  import { ResourceManagerPage, type ResourceManagerTab } from '@/pages/resource-manager';
  import { SettingsPage } from '@/pages/settings';
  import { UsagePage } from '@/pages/usage';
  import { WebBrowserPage } from '@/pages/web-browser';
  import { WorkflowsPage } from '@/pages/workflows';
  import { engineStreamStore, socketConnectionStore } from '@/shared/api';
  import { appSettingsStore } from '@/shared/config';
  import { backendClockStore } from '@/shared/lib';
  import {
    getNativeChatSlotBridge,
    notifyProjectCreated,
    openNativeNewSession
  } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { SplitSash } from '@/shared/ui/split-sash';
  import { workbenchLayoutStore } from './workbenchLayoutStore.svelte';
  import { resolveCurrentPendingAutoSignIn } from './pendingAutoSignInBridge';
  import WorkbenchRightPanel from './WorkbenchRightPanel.svelte';
  import WorkbenchStatusStrip from './WorkbenchStatusStrip.svelte';
  import WorkbenchTopBar from './WorkbenchTopBar.svelte';

  const nativeBridge = getNativeChatSlotBridge();
  let chatSlotEl = $state<HTMLDivElement | null>(null);
  let centerAreaEl = $state<HTMLElement | null>(null);
  let resourceOverlayTab = $state<ResourceManagerTab | null>(null);
  let usageOverlayOpen = $state(false);
  let projectAddedToast = $state<{
    project: ProjectSetupCreated;
    expiresAtMs: number;
    showStartAction: boolean;
  } | null>(null);

  let dragStartRailWidth = 0;
  let dragStartRightWidth = 0;
  let dragStartChatRatio = 0.46;
  let problemsDockHeight = $state(220);
  let dockDragPreviewHeight = $state(220);
  let dockDragging = $state(false);
  let dockSashEl = $state<HTMLDivElement | null>(null);
  let dockDragStartY = 0;
  let dockDragStartHeight = 220;
  let dockDragPointerId: number | null = null;
  let syncedInitialProblemsDock = false;

  const settingsOpen = $derived(workbenchNavigationStore.fullFrameScreen === 'settings');

  const chatVisible = $derived(
    workbenchNavigationStore.fullFrameScreen === null && !workbenchNavigationStore.secondaryExpanded
  );

  const showProblemsDock = $derived(
    workbenchNavigationStore.fullFrameScreen === null &&
      workbenchNavigationStore.bottomDock === 'problems'
  );

  const sessionOverrideInvalidator = createSessionOverrideInvalidator(
    untrack(() => sessionSelectionStore.selectedId),
    () => sessionInspectedTargetStore.clearFolderOverride()
  );

  $effect(() => {
    const currentSessionId = sessionSelectionStore.selectedId;
    untrack(() => {
      sessionOverrideInvalidator.sync(currentSessionId);
    });
  });

  $effect(() => {
    if (!appSettingsStore.hydrated || syncedInitialProblemsDock) return;
    syncedInitialProblemsDock = true;
    untrack(() => {
      if (appSettingsStore.settings.panels.problemsLocation === 'bottom') {
        workbenchNavigationStore.bottomDock = 'problems';
      }
    });
  });

  function startDockDrag(event: PointerEvent): void {
    if (event.button !== 0) return;
    event.preventDefault();
    dockDragStartY = event.clientY;
    dockDragStartHeight = problemsDockHeight;
    dockDragPreviewHeight = problemsDockHeight;
    dockDragPointerId = event.pointerId;
    dockDragging = true;
    // setDragShield(true) emits the full-window occluder synchronously in one IPC frame.
    nativeBridge?.setDragShield(true);
    try {
      (event.currentTarget as HTMLElement).setPointerCapture(event.pointerId);
    } catch {
      // Window and shield pointer listeners still drive and terminate the drag cleanly.
    }
  }

  function moveDockDrag(event: PointerEvent): void {
    if (!dockDragging) return;
    if (event.buttons === 0) {
      endDockDrag(event);
      return;
    }
    const deltaY = dockDragStartY - event.clientY;
    dockDragPreviewHeight = Math.max(120, Math.min(520, dockDragStartHeight + deltaY));
  }

  async function releaseDragShieldAfterLayout(): Promise<void> {
    await tick();
    if (!dockDragging) nativeBridge?.setDragShield(false);
  }

  function endDockDrag(event: PointerEvent | MouseEvent | undefined = undefined): void {
    if (!dockDragging) return;
    const pointerId =
      event && 'pointerId' in event ? event.pointerId : dockDragPointerId;
    dockDragging = false;
    dockDragPointerId = null;
    problemsDockHeight = dockDragPreviewHeight;
    if (pointerId !== null && dockSashEl) {
      try {
        if (dockSashEl.hasPointerCapture(pointerId)) {
          dockSashEl.releasePointerCapture(pointerId);
        }
      } catch {
        // Ignore release failures when pointer capture was already lost.
      }
    }
    void releaseDragShieldAfterLayout();
  }

  $effect(() => {
    if (!showProblemsDock && dockDragging) {
      untrack(() => endDockDrag());
    }
  });

  onDestroy(() => {
    if (dockDragging) {
      dockDragging = false;
      dockDragPointerId = null;
      nativeBridge?.setDragShield(false);
    }
  });

  function handleWindowKeyDown(event: KeyboardEvent): void {
    if ((event.metaKey || event.ctrlKey) && event.shiftKey && event.key.toLowerCase() === 'm') {
      event.preventDefault();
      workbenchNavigationStore.toggleBottomDock('problems');
      appSettingsStore.settings.panels.problemsLocation =
        workbenchNavigationStore.bottomDock === 'problems' ? 'bottom' : 'hidden';
    }
  }

  $effect(() => {
    const machine = socketConnectionStore.localEngineMachine;
    if (!machine) return;
    return untrack(() => {
      const stopRuns = workflowRunStore.watchMachine(machine);
      const stopNeeds = engineStreamStore.watchScope({ machine, topic: 'needs_me', key: null });
      return () => {
        stopNeeds();
        stopRuns();
      };
    });
  });

  $effect(() => {
    if (chatVisible && chatSlotEl) {
      nativeBridge?.setChatSlotElement(chatSlotEl);
    } else {
      nativeBridge?.setChatSlotElement(null);
    }
  });

  $effect(() => {
    const nowMs = backendClockStore.nowMs;
    if (projectAddedToast && nowMs >= projectAddedToast.expiresAtMs) {
      projectAddedToast = null;
    }
  });

  $effect(() => {
    const isAddRemoteOpen = addMachineModalStore.isOpen;
    const suspendedReason = projectSetupRequestStore.suspendedReason;
    if (suspendedReason !== 'add-remote') return;
    untrack(() => {
      projectSetupRequestStore.syncAddRemoteModal(
        isAddRemoteOpen,
        connectedRemoteMachineNames(machineDirectoryStore.list),
        workbenchNavigationStore.fullFrameScreen
      );
    });
  });

  $effect(() => {
    const screen = workbenchNavigationStore.fullFrameScreen;
    const suspendedReason = projectSetupRequestStore.suspendedReason;
    if (suspendedReason !== 'manage-remotes') return;
    untrack(() => {
      projectSetupRequestStore.syncFullFrameScreen(screen);
    });
  });

  // Globally consume pending auto-sign-in so Capsule `Use <Provider>` works even with Settings closed.
  $effect(() => {
    const resolution = resolveCurrentPendingAutoSignIn();
    if (resolution.kind === 'clear') {
      untrack(() => providerOpsStore.clearPendingAutoSignIn(resolution.provider));
    } else if (resolution.kind === 'open') {
      untrack(() => {
        providerOpsStore.clearPendingAutoSignIn(resolution.provider);
        providerSignInModalStore.open(resolution.target);
      });
    }
  });

  function startSessionForProject(projectId: string): void {
    projectAddedToast = null;
    workbenchNavigationStore.openFullFrame(null);
    if (workbenchNavigationStore.secondaryExpanded) {
      workbenchNavigationStore.toggleSecondaryExpanded();
    }
    openNativeNewSession(projectId);
  }

  function handleProjectCreated(
    project: ProjectSetupCreated,
    req: Extract<ProjectSetupRequest, { mode: 'setup' }>
  ): void {
    void projectDirectoryStore.reload();
    if (req.source === 'composer') {
      notifyProjectCreated(project.id, project.machine, project.title);
      req.onCreated?.(project);
      return;
    }
    if (req.source === 'projects') {
      req.onCreated?.(project);
      return;
    }
    if (req.source === 'rail' || req.source === 'command_palette') {
      req.onCreated?.(project);
      const noActiveSession =
        sessionDirectoryStore.list.length === 0 || !sessionSelectionStore.selectedId;
      if (noActiveSession) {
        startSessionForProject(project.id);
      } else {
        projectAddedToast = {
          project,
          expiresAtMs: backendClockStore.nowMs + 10_000,
          showStartAction: true
        };
      }
      return;
    }
    req.onCreated?.(project);
    projectAddedToast = {
      project,
      expiresAtMs: backendClockStore.nowMs + 8_000,
      showStartAction: true
    };
  }
</script>

<svelte:window
  onkeydown={handleWindowKeyDown}
  onpointermove={moveDockDrag}
  onpointerup={endDockDrag}
  onmouseup={endDockDrag}
  onpointercancel={endDockDrag}
  onblur={() => endDockDrag()}
/>

<div class="workbench" inert={settingsOpen}>
  <WorkbenchTopBar />

  <div class="body-row">
    {#if workbenchLayoutStore.railOpen}
      <aside class="rail-card" style:width={`${workbenchLayoutStore.railWidth}px`}>
        <SessionRail />
      </aside>

      <SplitSash
        ariaLabel="Resize sessions sidebar"
        onDragStart={() => (dragStartRailWidth = workbenchLayoutStore.railWidth)}
        onDragDelta={(dx) => workbenchLayoutStore.setRailWidth(dragStartRailWidth + dx)}
      />
    {/if}

    <div class="center-column">
      <main class="center-area" bind:this={centerAreaEl}>
      {#if workbenchNavigationStore.fullFrameScreen === 'projects'}
        <section class="full-frame-card">
          <ProjectsPage />
        </section>
      {:else if workbenchNavigationStore.fullFrameScreen === 'workflows'}
        <section class="full-frame-card">
          <WorkflowsPage
            root={sessionSelectionStore.selected?.checkoutRoot ?? sessionSelectionStore.selected?.root ?? ''}
            machine={sessionSelectionStore.selected?.machine ?? null}
            onBack={() => workbenchNavigationStore.openFullFrame(null)}
          />
        </section>
      {:else if workbenchNavigationStore.fullFrameScreen === 'build-board'}
        <section class="full-frame-card">
          <BuildBoardPage onBack={() => workbenchNavigationStore.openFullFrame(null)} />
        </section>
      {:else if workbenchNavigationStore.fullFrameScreen === 'agent-mail'}
        <section class="full-frame-card">
          <AgentMailPage onBack={() => workbenchNavigationStore.openFullFrame(null)} />
        </section>
      {:else if settingsOpen}
        <!-- SettingsPage renders as a sibling outside `.workbench` so `inert={settingsOpen}` freezes background panes without freezing Settings. -->
      {:else if workbenchNavigationStore.fullFrameScreen !== null}
        <section class="overlay-card">
          <h2>{workbenchNavigationStore.fullFrameScreen}</h2>
          <p class="muted">Wave 1/2 page mounts here (1:1 port of mac-command-bar).</p>
          <button
            type="button"
            class="return-btn"
            onclick={() => workbenchNavigationStore.openFullFrame(null)}
          >
            Back to Workspace
          </button>
        </section>
      {:else}
        {#if chatVisible}
          <div
            id="native-chat-slot"
            class="native-chat-slot"
            class:split={workbenchNavigationStore.hasSecondaryPane}
            style:flex={workbenchNavigationStore.hasSecondaryPane
              ? `0 0 ${(workbenchLayoutStore.chatSplitRatio * 100).toFixed(2)}%`
              : '1 1 0%'}
            bind:this={chatSlotEl}
          ></div>
        {/if}

        {#if chatVisible && workbenchNavigationStore.hasSecondaryPane && workbenchNavigationStore.activeSecondaryTab}
          <SplitSash
            ariaLabel="Resize chat and secondary pane"
            onDragStart={() => (dragStartChatRatio = workbenchLayoutStore.chatSplitRatio)}
            onDragDelta={(dx) => {
              const width = centerAreaEl?.clientWidth ?? 0;
              if (width > 120) {
                workbenchLayoutStore.setChatSplitRatio(dragStartChatRatio + dx / width);
              }
            }}
          />
        {/if}

        {#if workbenchNavigationStore.hasSecondaryPane && workbenchNavigationStore.activeSecondaryTab}
          {@const secondary = workbenchNavigationStore.activeSecondaryTab}
          <section class="secondary-card" class:browser-host={secondary.kind === 'web-browser'}>
            {#if secondary.kind === 'code-editor'}
              <CodeEditorPage
                target={secondary.payload?.target ?? null}
                path={secondary.payload?.path ?? null}
                line={secondary.payload?.line ?? null}
                tabId={secondary.id}
              />
            {:else if secondary.kind === 'git-changes'}
              <GitChangesPage
                target={secondary.payload?.target ?? null}
                focusPath={secondary.payload?.path ?? ''}
              />
            {:else if secondary.kind === 'git-history'}
              <GitHistoryPage
                target={secondary.payload?.target ?? null}
                historyPath={secondary.payload?.path ?? ''}
              />
            {:else if secondary.kind === 'pull-requests'}
              <PullRequestsPage
                target={secondary.payload?.target ?? null}
                prNumber={secondary.payload?.number ?? null}
                prRepo={secondary.payload?.repo ?? null}
                prUrl={secondary.payload?.url ?? null}
              />
            {:else if secondary.kind === 'web-browser'}
              <WebBrowserPage tabId={secondary.id} initialUrl={secondary.payload?.url ?? ''} />
            {:else}
              <div class="secondary-placeholder">
                <h3>{secondary.title}</h3>
                <p class="muted">
                  Side-by-side split pane ({secondary.kind}) —
                  Wave 1/2 page mounts here while native GPUIKit Chat stays live on the left.
                </p>
              </div>
            {/if}
          </section>
        {/if}
      {/if}
      </main>

      {#if showProblemsDock}
        <div
          class="dock-sash"
          class:dragging={dockDragging}
          role="separator"
          aria-orientation="horizontal"
          aria-label="Resize problems panel"
          bind:this={dockSashEl}
          onpointerdown={startDockDrag}
          onpointermove={moveDockDrag}
          onpointerup={endDockDrag}
          onpointercancel={endDockDrag}
          onlostpointercapture={endDockDrag}
        >
          <div class="dock-sash-line"></div>
        </div>
        {#if dockDragging}
          <div
            class="dock-drag-guide"
            style:bottom={`${dockDragPreviewHeight + 3}px`}
            aria-hidden="true"
          ></div>
          <div
            class="dock-resize-shield"
            aria-hidden="true"
            onpointermove={moveDockDrag}
            onpointerup={endDockDrag}
            onmouseup={endDockDrag}
            onpointercancel={endDockDrag}
          ></div>
        {/if}
        <section class="bottom-dock-card" style:height={`${problemsDockHeight}px`}>
          <ProblemsPage onReset={() => (problemsDockHeight = 220)} />
        </section>
      {/if}
    </div>

    {#if workbenchNavigationStore.rightPanelOpen && !workbenchNavigationStore.secondaryExpanded}
      <SplitSash
        ariaLabel="Resize right panel"
        onDragStart={() => (dragStartRightWidth = workbenchLayoutStore.rightPanelWidth)}
        onDragDelta={(dx) => workbenchLayoutStore.setRightPanelWidth(dragStartRightWidth - dx)}
      />

      <div class="right-column" style:width={`${workbenchLayoutStore.rightPanelWidth}px`}>
        <WorkbenchRightPanel />
      </div>
    {/if}
  </div>

  <WorkbenchStatusStrip
    onOpenResourceWorkspace={(tab) => {
      usageOverlayOpen = false;
      resourceOverlayTab = tab;
    }}
    onOpenUsageWorkspace={() => {
      resourceOverlayTab = null;
      usageOverlayOpen = true;
    }}
  />

  {#if resourceOverlayTab !== null}
    <ResourceManagerPage
      initialTab={resourceOverlayTab}
      onClose={() => (resourceOverlayTab = null)}
    />
  {/if}

  {#if usageOverlayOpen}
    <UsagePage onClose={() => (usageOverlayOpen = false)} />
  {/if}

  <ProjectSetupDialog
    onProjectCreated={handleProjectCreated}
    onAddRemote={() => addMachineModalStore.open()}
    onManageRemotes={() => workbenchNavigationStore.openFullFrame('settings', 'connections')}
  />

  {#if projectAddedToast}
    <div
      class="project-toast glass-popover"
      role="status"
      aria-live="polite"
      data-occludes-chat=""
      data-testid="project-added-toast"
    >
      <Check size={14} class="toast-check" />
      <span class="toast-copy">{projectAddedToast.project.title} added</span>
      {#if projectAddedToast.showStartAction}
        <button
          type="button"
          class="toast-action"
          onclick={() => startSessionForProject(projectAddedToast!.project.id)}
        >
          Start session
        </button>
      {/if}
      <button
        type="button"
        class="toast-dismiss"
        aria-label="Dismiss notification"
        onclick={() => (projectAddedToast = null)}
      >
        <X size={13} />
      </button>
    </div>
  {/if}
</div>

{#if settingsOpen}
  {#snippet remoteConnections()}
    <RemoteConnections />
  {/snippet}
  <SettingsPage
    initialSection={workbenchNavigationStore.settingsSection}
    onClose={() => workbenchNavigationStore.openFullFrame(null)}
    {remoteConnections}
  />
{/if}

<ProviderSignInModal />
<UsProxyPromptModal />
<AddMachineModal />

<style>
  .workbench { display: flex; flex-direction: column; width: 100%; height: 100%; background: transparent; overflow: hidden; }
  .body-row { display: flex; flex: 1; min-height: 0; padding: 0 6px; background: transparent; }
  .rail-card { display: flex; flex-direction: column; background: var(--color-rail); border-radius: var(--radius-md); overflow: hidden; flex-shrink: 0; min-height: 0; }
  .center-column { position: relative; display: flex; flex-direction: column; flex: 1; min-width: 0; min-height: 0; background: transparent; }
  .center-area { display: flex; flex: 1; min-width: 0; min-height: 0; background: transparent; }
  .bottom-dock-card { flex-shrink: 0; min-height: 120px; background: var(--color-surface-solid); border-radius: var(--radius-md); overflow: hidden; display: flex; flex-direction: column; }
  .dock-sash { position: relative; height: 8px; flex: 0 0 8px; cursor: row-resize; display: flex; align-items: center; justify-content: stretch; user-select: none; touch-action: none; z-index: 20; }
  .dock-sash-line { height: 2px; width: 100%; margin: 0 4px; border-radius: 999px; background: transparent; transition: background 80ms ease, height 80ms ease; }
  .dock-sash:hover .dock-sash-line, .dock-sash.dragging .dock-sash-line { height: 3px; background: var(--color-accent); }
  .dock-drag-guide { position: absolute; left: 4px; right: 4px; height: 3px; border-radius: 999px; background: var(--color-accent); box-shadow: 0 0 8px rgba(30, 215, 96, 0.45); pointer-events: none; z-index: 1001; }
  .dock-resize-shield { position: fixed; inset: 0; z-index: 1000; cursor: row-resize; background: transparent; }
  .native-chat-slot { min-width: 280px; min-height: 0; background: transparent; border-radius: var(--radius-md); pointer-events: none; }
  .full-frame-card { flex: 1; min-width: 0; min-height: 0; position: relative; display: flex; flex-direction: column; border-radius: var(--radius-md); overflow: hidden; background: var(--color-bg); }
  .secondary-card { flex: 1; min-width: 0; min-height: 0; background: var(--color-surface-solid); border-radius: var(--radius-md); overflow: hidden; display: flex; flex-direction: column; align-items: stretch; justify-content: flex-start; }
  .secondary-card.browser-host { background: transparent; }
  .overlay-card { flex: 1; min-width: 0; min-height: 0; background: var(--color-surface-solid); border-radius: var(--radius-md); overflow: hidden; display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 8px; padding: 20px; text-align: center; }
  .secondary-placeholder { max-width: 420px; margin: auto; padding: 20px; text-align: center; display: flex; flex-direction: column; gap: 6px; }
  .right-column { flex-shrink: 0; min-height: 0; height: 100%; }
  .return-btn { height: 30px; padding: 0 12px; border-radius: var(--radius-sm); border: 1px solid var(--color-field-border); background: var(--color-selected); color: var(--color-text); font-size: 12px; cursor: pointer; }
  .muted { color: var(--color-text-3); font-size: 11.5px; }
  .project-toast { position: fixed; bottom: 40px; left: 50%; transform: translateX(-50%); z-index: 260; display: inline-flex; align-items: center; gap: 10px; padding: 8px 10px 8px 12px; border-radius: var(--radius-md); color: var(--color-text); font-size: 12.5px; }
  .project-toast :global(.toast-check) { color: var(--color-accent); flex-shrink: 0; }
  .toast-copy { font-weight: 500; white-space: nowrap; }
  .toast-action { height: 24px; padding: 0 9px; border: none; border-radius: var(--radius-sm); background: var(--color-accent); color: var(--color-on-accent); font-size: 12px; font-weight: 600; cursor: pointer; white-space: nowrap; }
  .toast-action:hover { filter: brightness(1.06); }
  .toast-dismiss { display: inline-flex; align-items: center; justify-content: center; width: 22px; height: 22px; border: none; border-radius: 5px; background: transparent; color: var(--color-text-3); cursor: pointer; }
  .toast-dismiss:hover { background: var(--color-hover); color: var(--color-text); }
</style>
