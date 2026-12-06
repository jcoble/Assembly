<script lang="ts">
  /**
   * Unified right-panel target strip mounted above `file-explorer`, `source-control`,
   * `worktrees`, and `terminal`. Combines `OtherProjectPicker` (~34px single row when idle)
   * with `AgentCwdFollowBanner` while respecting the strict priority hierarchy:
   *   Explicit OpenAnotherProject Override > Agent CWD Follow View > Session Checkout > Project Root
   */
  import { untrack } from 'svelte';

  import { projectDirectoryStore } from '@/entities/project';
  import {
    agentCwdStore,
    buildAgentFollowFolderTarget,
    folderBasename,
    isAgentCwdDrifted,
    isAgentCwdFollowActive,
    normalizeCheckoutPath,
    sessionInspectedTargetStore,
    sessionSelectionStore,
    shouldShowExplicitTerminalBanner
  } from '@/entities/session';
  import type { RightPanelTabId } from '@/shared/routing';
  import { resolveProjectIdForObservedFolder } from '../model/otherProjectOptions';
  import AgentCwdFollowBanner from './AgentCwdFollowBanner.svelte';
  import OtherProjectPicker from './OtherProjectPicker.svelte';

  interface Props {
    activeTab: RightPanelTabId;
    onNewSessionHere?: (projectId: string, folder: string, machine: string) => void;
  }

  let { activeTab, onNewSessionHere }: Props = $props();

  const session = $derived(sessionSelectionStore.selected);
  const sessionId = $derived(session?.id ?? null);
  const folderOverride = $derived(sessionInspectedTargetStore.folderOverride);
  const activeAgentCwd = $derived(agentCwdStore.forSession(sessionId));

  const sessionBaseProjectRoot = $derived(
    session?.projectId ? (projectDirectoryStore.getById(session.projectId)?.rootPath ?? null) : null
  );
  const sessionCheckout = $derived(
    normalizeCheckoutPath(session?.checkoutRoot ?? session?.root ?? sessionBaseProjectRoot)
  );
  const sessionCheckoutLabel = $derived(folderBasename(sessionCheckout, 'session'));

  const resolvedObservedProjectId = $derived.by(() => {
    if (!session || !activeAgentCwd?.observedFolder) return null;
    return resolveProjectIdForObservedFolder({
      machine: activeAgentCwd.machine || session.machine || 'local',
      observedFolder: activeAgentCwd.observedFolder,
      observedRepoRoot: activeAgentCwd.observedRepoRoot,
      sameRepo: activeAgentCwd.sameRepo,
      projects: projectDirectoryStore.list,
      fallbackProjectId: session.projectId ?? null
    });
  });

  // Sync project-directory metadata into the session-layer store without violating FSD v2.1.
  $effect(() => {
    const id = sessionId;
    const baseRoot = sessionBaseProjectRoot;
    const observedProjectId = resolvedObservedProjectId;
    if (!id) return;
    untrack(() => {
      agentCwdStore.setSessionBaseRoot(id, baseRoot);
      agentCwdStore.setResolvedProjectId(id, observedProjectId);
    });
  });

  const drifted = $derived(isAgentCwdDrifted(activeAgentCwd, sessionCheckout));
  const followMode = $derived(agentCwdStore.followModeFor(sessionId));
  const autoFollow = $derived(agentCwdStore.autoFollow);
  const followFolderTarget = $derived(
    buildAgentFollowFolderTarget(session, activeAgentCwd, resolvedObservedProjectId)
  );
  const isFollowing = $derived(
    drifted &&
      folderOverride === null &&
      followFolderTarget !== null &&
      isAgentCwdFollowActive(followMode, autoFollow)
  );

  const explicitTerminalFolder = $derived(agentCwdStore.explicitTerminalFolderFor(sessionId));
  const showExplicitTerminalBanner = $derived(
    shouldShowExplicitTerminalBanner({
      sessionId,
      activeTab,
      folderOverride,
      explicitTerminalFolder
    })
  );

  const showFollowBanner = $derived(
    showExplicitTerminalBanner ||
      Boolean(
        sessionId &&
          activeAgentCwd &&
          drifted &&
          folderOverride === null &&
          (isFollowing || followMode !== 'dismissed')
      )
  );

  function handleSwitchView(): void {
    if (!sessionId || !followFolderTarget) return;
    agentCwdStore.switchViewToAgent(sessionId);
  }

  function handleToggleAutoFollow(enabled: boolean): void {
    agentCwdStore.setAutoFollow(enabled);
    if (enabled && sessionId && followFolderTarget) {
      agentCwdStore.switchViewToAgent(sessionId);
    } else if (!enabled && sessionId && followMode === 'paused') {
      agentCwdStore.setFollowMode(sessionId, 'manual');
    }
  }

  function handlePause(): void {
    if (!sessionId) return;
    agentCwdStore.pauseFollowing(sessionId);
  }

  function handleReturnToSession(): void {
    if (!sessionId) return;
    agentCwdStore.returnToSession(sessionId);
  }

  function handleDismiss(): void {
    if (!sessionId) return;
    agentCwdStore.dismissBanner(sessionId);
  }

  function handleOpenTerminalHere(): void {
    if (!sessionId || !followFolderTarget) return;
    agentCwdStore.openTerminalInFolder(sessionId, followFolderTarget);
  }

  function handleReturnTerminalToSession(): void {
    if (!sessionId) return;
    agentCwdStore.clearExplicitTerminalFolder(sessionId);
  }
</script>

<div class="target-strip" data-testid="workspace-target-strip">
  <OtherProjectPicker
    {onNewSessionHere}
    {activeAgentCwd}
    agentCwdDrifted={drifted}
  />

  {#if showFollowBanner && (activeAgentCwd || showExplicitTerminalBanner)}
    <AgentCwdFollowBanner
      {activeTab}
      agentCwd={activeAgentCwd}
      {explicitTerminalFolder}
      {sessionCheckoutLabel}
      {isFollowing}
      {autoFollow}
      canSwitchView={followFolderTarget !== null}
      onSwitchView={handleSwitchView}
      onToggleAutoFollow={handleToggleAutoFollow}
      onPause={handlePause}
      onReturnToSession={handleReturnToSession}
      onDismiss={handleDismiss}
      onOpenTerminalHere={handleOpenTerminalHere}
      onReturnTerminalToSession={handleReturnTerminalToSession}
    />
  {/if}
</div>

<style>
  .target-strip {
    flex-shrink: 0;
    display: flex;
    flex-direction: column;
    gap: 5px;
    padding: 3px 8px;
    background: var(--color-surface);
    border-bottom: 1px solid var(--color-border);
  }
</style>
