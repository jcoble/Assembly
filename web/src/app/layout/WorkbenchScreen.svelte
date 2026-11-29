<script lang="ts">
  import { untrack } from 'svelte';
  import { sessionSelectionStore } from '@/entities/session';
  import { workflowRunStore } from '@/entities/workflow-run';
  import { ProviderCliUpdateControl, ProviderUpdateControl } from '@/features/provider-updates';
  import { RemoteConnections } from '@/features/remote-connections';
  import { SessionRail } from '@/features/session-rail';
  import { AgentMailPage } from '@/pages/agent-mail';
  import { BuildBoardPage } from '@/pages/build-board';
  import { GitChangesPage } from '@/pages/git-changes';
  import { GitHistoryPage } from '@/pages/git-history';
  import { ProjectsPage } from '@/pages/projects';
  import { PullRequestsPage } from '@/pages/pull-requests';
  import { ResourceManagerPage, type ResourceManagerTab } from '@/pages/resource-manager';
  import { SettingsPage } from '@/pages/settings';
  import { UsagePage } from '@/pages/usage';
  import { WebBrowserPage } from '@/pages/web-browser';
  import { WorkflowsPage } from '@/pages/workflows';
  import { engineStreamStore, socketConnectionStore } from '@/shared/api';
  import { getNativeChatSlotBridge } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { SplitSash } from '@/shared/ui/split-sash';
  import { workbenchLayoutStore } from './workbenchLayoutStore.svelte';
  import WorkbenchRightPanel from './WorkbenchRightPanel.svelte';
  import WorkbenchStatusStrip from './WorkbenchStatusStrip.svelte';
  import WorkbenchTopBar from './WorkbenchTopBar.svelte';

  const nativeBridge = getNativeChatSlotBridge();
  let chatSlotEl = $state<HTMLDivElement | null>(null);
  let centerAreaEl = $state<HTMLElement | null>(null);
  let resourceOverlayTab = $state<ResourceManagerTab | null>(null);
  let usageOverlayOpen = $state(false);

  let dragStartRailWidth = 0;
  let dragStartRightWidth = 0;
  let dragStartChatRatio = 0.46;

  const chatVisible = $derived(
    workbenchNavigationStore.fullFrameScreen === null && !workbenchNavigationStore.secondaryExpanded
  );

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
</script>

<div class="workbench">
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
      {:else if workbenchNavigationStore.fullFrameScreen === 'settings'}
        {#snippet remoteConnections()}
          <RemoteConnections>
            {#snippet remoteProviders(machineName)}
              <ProviderUpdateControl profileId={machineName} {machineName} />
              <ProviderCliUpdateControl profileId={machineName} {machineName} />
            {/snippet}
          </RemoteConnections>
        {/snippet}
        <SettingsPage
          initialSection={workbenchNavigationStore.settingsSection}
          onClose={() => workbenchNavigationStore.openFullFrame(null)}
          {remoteConnections}
        />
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
          <section class="secondary-card">
            {#if secondary.kind === 'git-changes'}
              <GitChangesPage target={secondary.payload?.target ?? null} />
            {:else if secondary.kind === 'git-history'}
              <GitHistoryPage
                target={secondary.payload?.target ?? null}
                historyPath={secondary.payload?.path ?? ''}
              />
            {:else if secondary.kind === 'pull-requests'}
              <PullRequestsPage
                target={secondary.payload?.target ?? null}
                prNumber={secondary.payload?.number ?? null}
              />
            {:else if secondary.kind === 'web-browser'}
              <WebBrowserPage initialUrl={secondary.payload?.url ?? ''} />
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

    {#if workbenchNavigationStore.rightPanelOpen}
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
</div>

<style>
  .workbench { display: flex; flex-direction: column; width: 100%; height: 100%; background: transparent; overflow: hidden; }
  .body-row { display: flex; flex: 1; min-height: 0; padding: 0 6px; background: transparent; }
  .rail-card { display: flex; flex-direction: column; background: var(--color-rail); border-radius: var(--radius-md); overflow: hidden; flex-shrink: 0; min-height: 0; }
  .center-area { display: flex; flex: 1; min-width: 0; min-height: 0; background: transparent; }
  .native-chat-slot { min-width: 280px; min-height: 0; background: transparent; border-radius: var(--radius-md); pointer-events: none; }
  .full-frame-card { flex: 1; min-width: 0; min-height: 0; position: relative; display: flex; flex-direction: column; border-radius: var(--radius-md); overflow: hidden; background: var(--color-bg); }
  .secondary-card { flex: 1; min-width: 0; min-height: 0; background: var(--color-surface-solid); border-radius: var(--radius-md); overflow: hidden; display: flex; flex-direction: column; align-items: stretch; justify-content: flex-start; }
  .overlay-card { flex: 1; min-width: 0; min-height: 0; background: var(--color-surface-solid); border-radius: var(--radius-md); overflow: hidden; display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 8px; padding: 20px; text-align: center; }
  .secondary-placeholder { max-width: 420px; margin: auto; padding: 20px; text-align: center; display: flex; flex-direction: column; gap: 6px; }
  .right-column { flex-shrink: 0; min-height: 0; height: 100%; }
  .return-btn { height: 30px; padding: 0 12px; border-radius: var(--radius-sm); border: 1px solid var(--color-field-border); background: var(--color-selected); color: var(--color-text); font-size: 12px; cursor: pointer; }
  .muted { color: var(--color-text-3); font-size: 11.5px; }
</style>
