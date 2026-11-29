<script lang="ts">
  /**
   * ResourceManagerPanel.svelte — window-anchored Resource Manager sheet hosting
   * Live process footprint, Owned process inventory, and Workspace Space views.
   */
  import { untrack } from 'svelte';
  import Square from '@lucide/svelte/icons/square';

  import { sessionDirectoryStore } from '@/entities/session';
  import { backendClockStore } from '@/shared/lib';
  import { IconButton } from '@/shared/ui/icon-button';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  import {
    activatePlaywright,
    resetPlaywrightActivation
  } from '../model/playwrightService.ts';
  import {
    cancelReclaimDiskEntry,
    confirmReclaimDiskEntry,
    releaseResourceDiskRequests,
    resourceReclaimState
  } from '../model/resourceDiskStore.svelte.ts';
  import { describeReclaimQuestion } from '../model/resourceDiskViewModel.ts';
  import {
    askToStopResource,
    cancelStopResource,
    confirmStopResource,
    disposeResourceSampleRequests,
    refreshResourceSample,
    resourceSampleState,
    resourceStopState,
    setResourceManagerOpen
  } from '../model/resourceSampleStore.svelte.ts';
  import {
    formatResourceBytes,
    formatResourceCpu,
    resourceSessionKindLabel,
    shapeResourceSample,
    type ResourceSessionView
  } from '../model/resourceSampleViewModel.ts';
  import { describeStopQuestion, type ResourceStopTarget } from '../model/resourceStopModel.ts';
  import { resourceState } from '../model/resourceStore.svelte.ts';
  import type { ResourceDiskRoot } from '../model/resourceTypes.ts';
  import { deriveDiskRootsFromProcesses } from '../model/resourceViewModel.ts';
  import PlaywrightCard from './PlaywrightCard.svelte';
  import ResourceConfirmDialog from './ResourceConfirmDialog.svelte';
  import ResourceDiagnosticsStrip from './ResourceDiagnosticsStrip.svelte';
  import ResourceDiskSection from './ResourceDiskSection.svelte';
  import ResourcesWorkspace from './ResourcesWorkspace.svelte';
  import WorkspaceSpaceWorkspace from './WorkspaceSpaceWorkspace.svelte';

  export type ResourceManagerTab = 'footprint' | 'inventory' | 'space';

  interface Props {
    initialTab?: ResourceManagerTab;
    onClose?: () => void;
  }

  let { initialTab = 'footprint', onClose }: Props = $props();

  let activeTab = $state<ResourceManagerTab>('footprint');
  let collapsed = $state<Record<string, boolean>>({});

  $effect(() => {
    activeTab = initialTab;
  });

  const snapshot = $derived(resourceSampleState.snapshot);
  const native = $derived(snapshot?.native ?? null);
  const frontend = $derived(snapshot?.frontend ?? null);
  const view = $derived(native ? shapeResourceSample(native) : null);
  const stopQuestion = $derived(
    resourceStopState.target ? describeStopQuestion(resourceStopState.target) : null
  );
  const reclaimQuestion = $derived(
    resourceReclaimState.entry ? describeReclaimQuestion(resourceReclaimState.entry) : null
  );

  const sessionRoots = $derived.by((): ResourceDiskRoot[] => {
    const derivedFromProc = deriveDiskRootsFromProcesses(resourceState.snapshot?.processes ?? []);
    const byPath = new Map<string, ResourceDiskRoot>(derivedFromProc.map((r) => [r.path, r]));
    for (const session of sessionDirectoryStore.list) {
      const path = session.checkoutRoot ?? session.root;
      if (!path || byPath.has(path)) continue;
      byPath.set(path, {
        repositoryId: session.projectId ?? session.project ?? 'unassigned',
        workspaceId: session.title ?? path,
        path,
        kind: 'worktree',
        protection: 'active'
      });
    }
    return [...byPath.values()].sort((a, b) => a.path.localeCompare(b.path));
  });

  $effect(() =>
    untrack(() => {
      void refreshResourceSample();
      activatePlaywright();
      return () => {
        resetPlaywrightActivation();
        disposeResourceSampleRequests();
        releaseResourceDiskRequests();
      };
    })
  );

  function close(): void {
    setResourceManagerOpen(false);
    onClose?.();
  }

  function toggle(id: string): void {
    collapsed = { ...collapsed, [id]: !collapsed[id] };
  }

  function stopSession(workspace: string, session: ResourceSessionView): void {
    const target: ResourceStopTarget = {
      scope: 'session',
      label: `${session.label} in ${workspace}`,
      ownedId: session.ownedId,
      rootPid: session.rootPid,
      pids: session.processes.map((process) => process.pid)
    };
    askToStopResource(target);
  }

  function stopProcess(session: ResourceSessionView, pid: number, name: string): void {
    askToStopResource({
      scope: 'process',
      label: `${name} (PID ${pid})`,
      ownedId: session.ownedId,
      rootPid: pid,
      pids: [pid]
    });
  }

  function closeOnEscape(event: KeyboardEvent): void {
    if (resourceStopState.target || resourceReclaimState.entry) return;
    if (event.key === 'Escape') {
      event.stopPropagation();
      close();
    }
  }
</script>

<svelte:window onkeydown={closeOnEscape} />

<div
  class="dismiss-backdrop"
  data-occludes-chat
  aria-hidden="true"
  onpointerdown={(event) => {
    event.stopPropagation();
    close();
  }}
></div>

<dialog
  id="resource-manager-panel"
  open
  class="resource-manager"
  aria-modal="false"
  aria-labelledby="resource-manager-title"
  data-occludes-chat
  data-testid="resource-manager-panel"
>
  <header class="manager-header">
    <div class="header-left">
      <p class="context">Live process footprint</p>
      <h2 id="resource-manager-title">Resource Manager</h2>
    </div>

    <div class="view-tabs" role="tablist" aria-label="Resource views">
      <button
        type="button"
        role="tab"
        aria-selected={activeTab === 'footprint'}
        class:active={activeTab === 'footprint'}
        data-testid="resource-tab-footprint"
        onclick={() => (activeTab = 'footprint')}
      >
        Live Footprint
      </button>
      <button
        type="button"
        role="tab"
        aria-selected={activeTab === 'inventory'}
        class:active={activeTab === 'inventory'}
        data-testid="resource-tab-inventory"
        onclick={() => (activeTab = 'inventory')}
      >
        Owned Inventory
      </button>
      <button
        type="button"
        role="tab"
        aria-selected={activeTab === 'space'}
        class:active={activeTab === 'space'}
        data-testid="resource-tab-space"
        onclick={() => (activeTab = 'space')}
      >
        Workspace Space
      </button>
    </div>

    <div class="header-actions">
      {#if native}
        <p class="headline-totals" aria-label="Combined CPU, physical footprint and resident RSS usage">
          <span>{formatResourceCpu(native.totals.cpuPercent)}</span>
          <span aria-hidden="true">·</span>
          <strong>{formatResourceBytes(native.totals.physicalFootprintBytes)} Σ Physical footprint</strong>
          <span>RSS {formatResourceBytes(native.totals.rssBytes)}</span>
        </p>
      {/if}
      {#if activeTab === 'footprint'}
        <button
          type="button"
          class="quiet-action"
          onclick={() => void refreshResourceSample()}
          disabled={resourceSampleState.loading}
        >
          {#if resourceSampleState.loading}<WorkingSpinner size={12} /> Reading…{:else}Refresh{/if}
        </button>
      {/if}
      <button
        type="button"
        class="close-action"
        aria-label="Close Resource Manager"
        data-testid="resource-manager-close"
        onclick={close}
      >×</button>
    </div>
  </header>

  {#if activeTab === 'footprint'}
    <div class="column-headings" aria-hidden="true">
      <span>Workspace / session / process</span>
      <span>CPU%</span>
      <span>Physical footprint</span>
      <span></span>
    </div>

    <div class="manager-body">
      {#if resourceSampleState.error}
        <p class="message error">{resourceSampleState.error}</p>
      {/if}
      {#if resourceStopState.error}
        <p class="message error">{resourceStopState.error}</p>
      {:else if resourceStopState.receipt}
        <p class="message receipt">{resourceStopState.receipt}</p>
      {/if}

      <ResourceDiagnosticsStrip {native} {frontend} />

      {#if view}
        {#if view.groups.length === 0}
          <p class="message empty">No terminal or conversation processes are running.</p>
        {:else}
          <div class="workspace-list" data-testid="resource-manager-tree">
            {#each view.groups as group (group.id)}
              <section class="workspace-group">
                <div class="row-shell">
                  <button
                    type="button"
                    class="tree-row workspace-row"
                    aria-expanded={!collapsed[group.id]}
                    onclick={() => toggle(group.id)}
                  >
                    <span class="tree-label">
                      <span class:collapsed={collapsed[group.id]} class="disclosure" aria-hidden="true">▾</span>
                      <span><small>Workspace</small><strong>{group.workspace}</strong></span>
                    </span>
                    <span class="metric">{formatResourceCpu(group.totals.cpuPercent)}</span>
                    <span class="metric">{formatResourceBytes(group.totals.physicalFootprintBytes)}</span>
                  </button>
                </div>

                {#if !collapsed[group.id]}
                  {#each group.sessions as session (session.id)}
                    <div class="session-group">
                      <div class="row-shell">
                        <button
                          type="button"
                          class="tree-row session-row"
                          aria-expanded={!collapsed[session.id]}
                          onclick={() => toggle(session.id)}
                        >
                          <span class="tree-label">
                            <span class:collapsed={collapsed[session.id]} class="disclosure" aria-hidden="true">▾</span>
                            <span>
                              <strong>{session.label}</strong>
                              <small>
                                {resourceSessionKindLabel(session.kind)} · {session.totals.processCount}
                                {session.totals.processCount === 1 ? 'process' : 'processes'}
                              </small>
                            </span>
                          </span>
                          <span class="metric">{formatResourceCpu(session.totals.cpuPercent)}</span>
                          <span class="metric">{formatResourceBytes(session.totals.physicalFootprintBytes)}</span>
                        </button>
                        <span class="row-action">
                          <IconButton
                            size="xs"
                            label={`Stop ${session.label} and its ${session.totals.processCount} ${session.totals.processCount === 1 ? 'process' : 'processes'}`}
                            onclick={() => stopSession(group.workspace, session)}
                          >
                            <Square size={12} />
                          </IconButton>
                        </span>
                      </div>

                      {#if !collapsed[session.id]}
                        {#each session.processes as process (process.pid)}
                          <div class="row-shell">
                            <div class="tree-row process-row">
                              <span class="process-name">
                                <strong>{process.name}</strong>
                                <small>PID {process.pid}</small>
                              </span>
                              <span class="metric">{formatResourceCpu(process.cpuPercent)}</span>
                              <span class="metric">{formatResourceBytes(process.physicalFootprintBytes)}</span>
                            </div>
                            <span class="row-action">
                              <IconButton
                                size="xs"
                                label={`Stop ${process.name}, PID ${process.pid}`}
                                onclick={() => stopProcess(session, process.pid, process.name)}
                              >
                                <Square size={12} />
                              </IconButton>
                            </span>
                          </div>
                        {/each}
                      {/if}
                    </div>
                  {/each}
                {/if}
              </section>
            {/each}
          </div>
        {/if}

        <section class="app-group" aria-labelledby="this-app-title">
          <div class="tree-row app-row">
            <span class="tree-label">
              <span class="app-mark" aria-hidden="true"></span>
              <span><small>Application</small><strong id="this-app-title">This app</strong></span>
            </span>
            <span class="metric">{formatResourceCpu(view.appTotals.cpuPercent)}</span>
            <span class="metric">{formatResourceBytes(view.appTotals.physicalFootprintBytes)}</span>
          </div>
          {#if view.appParts.length === 0}
            <p class="message app-empty">The app process tree is not available in this sample.</p>
          {:else}
            {#each view.appParts as part (part.pid)}
              <div class="tree-row process-row app-part">
                <span class="process-name"><strong>{part.label}</strong><small>PID {part.pid}</small></span>
                <span class="metric">{formatResourceCpu(part.cpuPercent)}</span>
                <span class="metric">{formatResourceBytes(part.physicalFootprintBytes)}</span>
              </div>
            {/each}
          {/if}
        </section>
      {:else if resourceSampleState.loading}
        <p class="message"><WorkingSpinner size={12} /> Reading the live process tree…</p>
      {:else}
        <p class="message">
          {resourceSampleState.unavailableReason ?? 'Resource usage is available in the desktop app.'}
        </p>
      {/if}

      <ResourceDiskSection nowMs={backendClockStore.nowMs} />

      <section class="playwright-group" aria-label="Playwright processes">
        <PlaywrightCard />
      </section>
    </div>
  {:else if activeTab === 'inventory'}
    <div class="manager-body">
      <ResourcesWorkspace spaceRoots={sessionRoots} />
    </div>
  {:else}
    <div class="manager-body">
      <WorkspaceSpaceWorkspace roots={sessionRoots} />
    </div>
  {/if}
</dialog>

<ResourceConfirmDialog
  question={stopQuestion}
  open={resourceStopState.target !== null}
  busy={resourceStopState.busy}
  onCancel={cancelStopResource}
  onConfirm={() => void confirmStopResource()}
/>

<ResourceConfirmDialog
  question={reclaimQuestion}
  open={resourceReclaimState.entry !== null}
  busy={resourceReclaimState.busy}
  onCancel={cancelReclaimDiskEntry}
  onConfirm={() => void confirmReclaimDiskEntry()}
/>

<style>
  .resource-manager {
    position: fixed;
    left: 12px;
    right: auto;
    bottom: 34px;
    z-index: 140;
    display: grid;
    width: min(920px, calc(100vw - 24px));
    min-height: 440px;
    max-height: min(76vh, 740px);
    grid-template-rows: auto auto minmax(0, 1fr);
    overflow: hidden;
    border: 1px solid var(--color-field-border);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    color: var(--color-text);
    box-shadow: var(--shadow-lg);
    font-size: 13px;
    margin: 0;
    padding: 0;
  }

  .manager-header {
    display: flex;
    flex-wrap: wrap;
    min-height: 54px;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    padding: 8px 10px 8px 14px;
    border-bottom: 1px solid var(--color-border);
    background: var(--color-bg);
  }

  .view-tabs {
    display: inline-flex;
    align-items: center;
    gap: 2px;
    padding: 3px;
    border-radius: var(--radius-sm);
    background: var(--color-surface);
    border: 1px solid var(--color-border);
  }

  .view-tabs button {
    border: 0;
    border-radius: 4px;
    padding: 4px 9px;
    background: transparent;
    color: var(--color-text-2);
    font-size: 12px;
    cursor: pointer;
  }

  .view-tabs button:hover {
    color: var(--color-text);
    background: var(--color-hover);
  }

  .view-tabs button.active {
    background: var(--color-elevated);
    color: var(--color-text);
    font-weight: 550;
  }

  h2, p { margin: 0; }
  h2 { font-size: 16px; line-height: 1.2; font-weight: 650; }
  .context, small { color: var(--color-text-2); }
  .context { margin-bottom: 2px; font-size: 11.5px; letter-spacing: 0.035em; }
  small { font-size: 12px; }
  .header-actions { display: flex; align-items: center; gap: 8px; }
  .headline-totals { display: flex; align-items: baseline; gap: 6px; white-space: nowrap; font-variant-numeric: tabular-nums; }
  .headline-totals span { color: var(--color-text-2); }

  button { font: inherit; }
  .quiet-action, .close-action {
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--color-text-2);
    cursor: pointer;
  }
  .quiet-action { padding: 5px 7px; }
  .close-action { width: 26px; height: 26px; padding: 0; font-size: 19px; line-height: 1; }
  .quiet-action:hover:not(:disabled), .close-action:hover { background: var(--color-hover); color: var(--color-text); }
  button:focus-visible { outline: none; box-shadow: var(--focus-ring); }
  button:disabled { cursor: wait; opacity: 0.55; }

  .column-headings, .tree-row {
    display: grid;
    grid-template-columns: minmax(0, 1fr) 66px 124px;
    align-items: center;
  }
  .column-headings {
    grid-template-columns: minmax(0, 1fr) 66px 124px 34px;
    min-height: 28px;
    padding: 0 12px;
    border-bottom: 1px solid var(--color-border);
    color: var(--color-text-3);
    background: var(--color-elevated);
    font-size: 12px;
  }
  .column-headings span:not(:first-child) { text-align: right; }
  .manager-body { min-height: 0; overflow: auto; overscroll-behavior: contain; }

  .workspace-group + .workspace-group, .app-group, .playwright-group { border-top: 1px solid var(--color-border); }
  .row-shell { position: relative; }
  .tree-row { box-sizing: border-box; min-height: 34px; width: 100%; padding: 5px 40px 5px 12px; }
  button.tree-row { border: 0; text-align: left; color: inherit; cursor: pointer; }
  button.tree-row:hover { background: var(--color-hover); }
  .workspace-row { background: var(--color-surface); }
  .session-row { padding-left: 28px; background: color-mix(in srgb, var(--color-surface) 74%, var(--color-bg)); }
  .process-row { min-height: 31px; padding-left: 58px; border-top: 1px solid color-mix(in srgb, var(--color-border) 58%, transparent); background: var(--color-bg); }
  .app-row { background: var(--color-surface); }
  .app-part { padding-left: 38px; }
  .row-action { position: absolute; top: 50%; right: 6px; transform: translateY(-50%); opacity: 0.6; transition: opacity 120ms ease; }
  .row-shell:hover .row-action, .row-action:focus-within { opacity: 1; }

  .tree-label, .process-name { display: flex; min-width: 0; align-items: center; gap: 8px; }
  .tree-label > span:last-child, .process-name { min-width: 0; display: grid; gap: 1px; }
  .tree-label strong, .process-name strong { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-weight: 560; }
  .disclosure { display: inline-grid; width: 10px; place-items: center; color: var(--color-text-3); transition: transform 120ms ease; }
  .disclosure.collapsed { transform: rotate(-90deg); }
  .app-mark { width: 6px; height: 14px; border-radius: 2px; background: var(--color-accent); }
  .metric { text-align: right; color: var(--color-text-2); font-variant-numeric: tabular-nums; }
  .message { padding: 18px 14px; color: var(--color-text-2); }
  .error { color: var(--color-bad); border-bottom: 1px solid var(--color-border); }
  .receipt { padding: 10px 14px; border-bottom: 1px solid var(--color-border); }
  .empty { border-bottom: 1px solid var(--color-border); }
  .app-empty { padding-left: 38px; background: var(--color-bg); }
</style>
