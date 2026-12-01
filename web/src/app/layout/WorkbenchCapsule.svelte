<!--
  WorkbenchCapsule.svelte — Spotify-inspired Dual-Orb Morphing Capsule for the top-left chrome.
  • At rest: ONLY Orb 1 (30px) is visible, with a subtle outer ring when downloading, update ready,
    or onboarding (X/5). Static visual amber count pip shows Build Board needs (never a tiny click trap).
  • Hover (or while a menu is open): Orb 2 glides smoothly out to the right inside the frosted pill
    in a non-drag zone so 100% of BOTH orbs are cleanly clickable with 0px tab jitter.
  • Orb 1 click → App Menu (Build Board [4], Projects, Workflows, Messages, Settings, Update).
  • Orb 2 click → Status / Setup / Updates / Machines / Subscriptions popover.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ArrowDownToLine from '@lucide/svelte/icons/arrow-down-to-line';
  import Columns2 from '@lucide/svelte/icons/columns-2';
  import FolderOpen from '@lucide/svelte/icons/folder-open';
  import Home from '@lucide/svelte/icons/home';
  import MessagesSquare from '@lucide/svelte/icons/messages-square';
  import Plug from '@lucide/svelte/icons/plug';
  import Settings from '@lucide/svelte/icons/settings';
  import Workflow from '@lucide/svelte/icons/workflow';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import { providerDirectoryStore } from '@/entities/provider';
  import { sessionDirectoryStore } from '@/entities/session';
  import { githubAuthStore, isGitHubConnected } from '@/features/github-auth';
  import { BuildBoardButton } from '@/pages/build-board';
  import { buildUnifiedProviders } from '@/pages/settings';
  import { socketConnectionStore } from '@/shared/api';
  import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { deriveCapsuleState } from './capsuleModel';
  import CapsuleStatusPopover from './CapsuleStatusPopover.svelte';

  let hovered = $state(false);
  let openMenu = $state<'app' | 'status' | null>(null);
  let boardOpen = $state(false);
  let boardBadge = $state(0);

  const remoteMachines = $derived(
    machineDirectoryStore.list.filter(
      (machine) => !machine.local && machine.kind !== 'local' && Boolean(machine.name)
    )
  );

  const watchKey = $derived(
    [
      socketConnectionStore.localEngineMachine ?? '',
      ...remoteMachines.map(
        (m) =>
          `${m.name}:${isMachineConnected(m) ? '1' : '0'}:${machineDirectoryStore.engineIdFor(m.name) ?? ''}`
      )
    ].join('|')
  );

  // Keep local + connected mirrored remote provider streams hydrated (zero polling).
  $effect(() => {
    void watchKey;
    const localEngine = socketConnectionStore.localEngineMachine;
    const connectedRemotes = remoteMachines.filter(isMachineConnected);
    const engineIds = connectedRemotes
      .map((remote) => machineDirectoryStore.engineIdFor(remote.name))
      .filter((id): id is string => Boolean(id));
    return untrack(() => {
      const stops: (() => void)[] = [];
      if (localEngine) {
        stops.push(providerDirectoryStore.watchMachine(localEngine));
        void providerDirectoryStore.refreshAgents('');
      }
      for (const engineId of engineIds) {
        stops.push(providerDirectoryStore.watchMachine(engineId));
      }
      for (const remote of connectedRemotes) {
        void providerDirectoryStore.refreshAgents(remote.name);
      }
      return () => {
        for (const stop of stops) stop();
      };
    });
  });

  // Acquire GitHub status store passively while mounted so onboarding step 4 stays accurate.
  $effect(() => untrack(() => githubAuthStore.acquire()));

  const providers = $derived(
    buildUnifiedProviders({
      localEngineMachine: socketConnectionStore.localEngineMachine,
      machines: machineDirectoryStore.list,
      remoteEngineIds: machineDirectoryStore.engineByName,
      records: providerDirectoryStore.list,
      agentsByMachine: providerDirectoryStore.agentsByMachine,
      localInstalledAdapters: {},
      disabledIds: providerDirectoryStore.disabledIds
    })
  );

  // Zero-CPU lazy auto-check for any unverified enabled provider host (local or remote).
  $effect(() => {
    for (const entry of providers) {
      if (!entry.enabled) continue;
      for (const host of entry.hosts) {
        if (!host.engineMachine || !host.entityId) continue;
        if (host.record && (host.record.checkedMs !== null || host.record.authState === 'checking')) {
          continue;
        }
        const machine = host.engineMachine;
        const entityId = host.entityId;
        const record = host.record;
        untrack(() => {
          void providerDirectoryStore.ensureChecked({ entityId, machine, record });
        });
      }
    }
  });

  const signedInProviderCount = $derived(
    providers.filter((p) => p.enabled && p.hosts.some((h) => h.state === 'signed_in')).length
  );

  const needsSignInCount = $derived(
    providers.filter((p) => p.enabled && Boolean(p.needsSignInHost)).length
  );

  const onboardingDismissed = $derived(
    preferencesStore.get(PREFERENCE_KEYS.onboardingDismissed) === true
  );

  const capsule = $derived(
    deriveCapsuleState({
      machines: machineDirectoryStore.list,
      signedInProviderCount,
      needsSignInCount,
      sessionCount: sessionDirectoryStore.list.length,
      secondaryTabCount: workbenchNavigationStore.secondaryTabs.length,
      githubConnected: isGitHubConnected(githubAuthStore.settings),
      remoteMachineCount: remoteMachines.length,
      onboardingDismissed
    })
  );

  // Hover glides Orb 2 out cleanly; clicking either orb latches it open while its popover is open.
  const expanded = $derived(hovered || openMenu !== null);

  // Determinate SVG ring geometry (0% idle GPU — updates only on discrete state ticks).
  const ringRadius = 12.5;
  const ringCircumference = 2 * Math.PI * ringRadius;
  const ringFraction = $derived.by(() => {
    if (capsule.signal === 'downloading') {
      return (capsule.update.percent ?? 25) / 100;
    }
    if (capsule.signal === 'update_ready') {
      return 1;
    }
    if (capsule.signal === 'onboarding') {
      return capsule.completedSteps / Math.max(1, capsule.totalSteps);
    }
    return 0;
  });
  const ringOffset = $derived(ringCircumference * (1 - ringFraction));

  function closeMenus(): void {
    openMenu = null;
  }

  function toggleMenu(which: 'app' | 'status'): void {
    boardOpen = false;
    openMenu = openMenu === which ? null : which;
  }

  function openBuildBoardPopover(): void {
    openMenu = null;
    boardOpen = !boardOpen;
  }

  function navigateFullFrame(
    screen: 'projects' | 'workflows' | 'build-board' | 'agent-mail' | 'settings',
    section: string | undefined = undefined
  ): void {
    openMenu = null;
    boardOpen = false;
    workbenchNavigationStore.openFullFrame(screen, section);
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === 'Escape' && openMenu !== null) {
      event.stopPropagation();
      openMenu = null;
      return;
    }
    if ((event.metaKey || event.ctrlKey) && !event.shiftKey && !event.altKey) {
      if (event.key.toLowerCase() === 'b') {
        event.preventDefault();
        openBuildBoardPopover();
      } else if (event.key === ',') {
        event.preventDefault();
        navigateFullFrame('settings');
      }
    }
  }}
/>

<div class="capsule-anchor">
  <div
    class="capsule-shell"
    class:expanded
    class:latched={openMenu !== null}
    role="group"
    aria-label="Assembly menu and workspace status"
    onmouseenter={() => (hovered = true)}
    onmouseleave={() => (hovered = false)}
  >
    <!-- Orb 1: Main Assembly App Menu Orb (shows ambient ring when collapsed) -->
    <div class="orb-wrap">
      {#if !expanded && ringFraction > 0}
        <svg class="ambient-ring" viewBox="0 0 32 32" aria-hidden="true">
          <circle cx="16" cy="16" r="14.5" class="ring-track" />
          <circle
            cx="16"
            cy="16"
            r="14.5"
            class="ring-arc"
            stroke-dasharray={2 * Math.PI * 14.5}
            stroke-dashoffset={2 * Math.PI * 14.5 * (1 - ringFraction)}
          />
        </svg>
      {/if}

      <button
        type="button"
        class="orb-primary"
        class:active={openMenu === 'app'}
        aria-label="Assembly menu"
        aria-expanded={openMenu === 'app'}
        aria-haspopup="menu"
        data-testid="capsule-main-orb"
        onclick={(event) => {
          event.stopPropagation();
          toggleMenu('app');
        }}
      >
        <Home size={14} strokeWidth={2.1} aria-hidden="true" />
      </button>

      {#if boardBadge > 0}
        <span
          class="board-pip"
          title={`Build Board — ${boardBadge} waiting (open Menu or press ⌘B)`}
          aria-hidden="true"
        >
          {boardBadge > 99 ? '99+' : boardBadge}
        </span>
      {/if}
    </div>

    <!-- Orb 2: Companion Hover Slide-Out Orb (Connections, Providers, Updates, Setup) -->
    <button
      type="button"
      class="orb-companion"
      class:visible={expanded}
      class:active={openMenu === 'status'}
      class:update-ready={capsule.signal === 'update_ready'}
      aria-label={capsule.signal === 'update_ready'
        ? 'Updates, agents and machines'
        : capsule.signal === 'onboarding'
          ? `Getting started ${capsule.completedSteps} of ${capsule.totalSteps}`
          : 'Agents and machines'}
      aria-expanded={openMenu === 'status'}
      aria-haspopup="dialog"
      tabindex={expanded ? 0 : -1}
      data-testid="capsule-companion-orb"
      onclick={(event) => {
        event.stopPropagation();
        toggleMenu('status');
      }}
    >
      {#if ringFraction > 0}
        <svg class="orb-ring" viewBox="0 0 28 28" aria-hidden="true">
          <circle cx="14" cy="14" r={ringRadius} class="ring-track" />
          <circle
            cx="14"
            cy="14"
            r={ringRadius}
            class="ring-arc"
            stroke-dasharray={ringCircumference}
            stroke-dashoffset={ringOffset}
          />
        </svg>
      {/if}

      {#if capsule.signal === 'update_ready'}
        <ArrowDownToLine size={13} strokeWidth={2.2} aria-hidden="true" />
      {:else if capsule.signal === 'downloading'}
        <span class="orb-count">
          {capsule.update.percent !== null ? `${capsule.update.percent}` : '↓'}
        </span>
      {:else if capsule.signal === 'onboarding'}
        <span class="orb-count">{capsule.completedSteps}/{capsule.totalSteps}</span>
      {:else}
        <Plug size={13} strokeWidth={2} aria-hidden="true" />
        {#if capsule.signal === 'attention'}
          <span class="orb-attention-dot" aria-hidden="true"></span>
        {/if}
      {/if}
    </button>
  </div>
</div>

{#if openMenu !== null}
  <div
    class="dismiss-backdrop"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      closeMenus();
    }}
  ></div>
{/if}

{#if openMenu === 'app'}
  <div
    class="app-menu glass-popover"
    role="menu"
    tabindex="-1"
    aria-label="Assembly navigation"
    data-testid="capsule-app-menu"
    data-occludes-chat
    onpointerdown={(event) => event.stopPropagation()}
  >
    <button type="button" class="app-menu-item" role="menuitem" onclick={openBuildBoardPopover}>
      <Columns2 size={14} aria-hidden="true" />
      <span class="flex-1">Build Board</span>
      {#if boardBadge > 0}
        <span class="menu-badge">{boardBadge > 99 ? '99+' : boardBadge}</span>
      {:else}
        <span class="menu-kbd">⌘B</span>
      {/if}
    </button>

    <button
      type="button"
      class="app-menu-item"
      role="menuitem"
      onclick={() => navigateFullFrame('projects')}
    >
      <FolderOpen size={14} aria-hidden="true" />
      <span class="flex-1">Projects</span>
    </button>

    <button
      type="button"
      class="app-menu-item"
      role="menuitem"
      onclick={() => navigateFullFrame('workflows')}
    >
      <Workflow size={14} aria-hidden="true" />
      <span class="flex-1">Workflows</span>
    </button>

    <button
      type="button"
      class="app-menu-item"
      role="menuitem"
      onclick={() => navigateFullFrame('agent-mail')}
    >
      <MessagesSquare size={14} aria-hidden="true" />
      <span class="flex-1">Messages</span>
    </button>

    <div class="app-menu-sep" role="separator"></div>

    <button
      type="button"
      class="app-menu-item"
      role="menuitem"
      onclick={() => navigateFullFrame('settings', 'plugins')}
    >
      <Settings size={14} aria-hidden="true" />
      <span class="flex-1">Settings</span>
      <span class="menu-kbd">⌘,</span>
    </button>

    {#if capsule.update.actionable}
      <button
        type="button"
        class="app-menu-item"
        role="menuitem"
        onclick={() => {
          openMenu = 'status';
        }}
      >
        <ArrowDownToLine size={14} aria-hidden="true" />
        <span class="flex-1">Update Assembly now</span>
        <span class="update-dot" aria-hidden="true"></span>
      </button>
    {/if}
  </div>
{:else if openMenu === 'status'}
  <CapsuleStatusPopover {capsule} {providers} onClose={closeMenus} />
{/if}

<BuildBoardButton
  bind:open={boardOpen}
  hideTrigger
  align="left"
  onBadgeChange={(count) => (boardBadge = count)}
/>

<style>
  .capsule-anchor { position: relative; width: 32px; height: 32px; flex-shrink: 0; }
  .capsule-shell {
    position: absolute; left: 0; top: 50%; transform: translateY(-50%); z-index: 120;
    display: inline-flex; align-items: center; height: 32px; width: 32px; padding: 2px;
    border-radius: 999px; border: 1px solid transparent; background: transparent;
    transition: width 160ms cubic-bezier(0.22, 1, 0.36, 1), background 140ms ease, border-color 140ms ease, box-shadow 140ms ease;
  }
  .capsule-shell.expanded {
    width: 66px; background: color-mix(in srgb, var(--color-elevated) 94%, transparent);
    border-color: var(--color-border); box-shadow: var(--shadow-sm); backdrop-filter: blur(10px);
  }
  .capsule-shell.latched { border-color: color-mix(in srgb, var(--color-accent) 50%, var(--color-border)); }
  .orb-wrap { position: relative; width: 28px; height: 28px; display: inline-flex; align-items: center; justify-content: center; flex-shrink: 0; }
  .ambient-ring { position: absolute; inset: -2px; width: 32px; height: 32px; transform: rotate(-90deg); pointer-events: none; }
  .orb-primary {
    display: inline-flex; align-items: center; justify-content: center; width: 26px; height: 26px;
    border-radius: 999px; border: none; background: var(--color-accent); color: var(--color-on-accent);
    cursor: pointer; transition: filter 130ms ease;
  }
  .orb-primary:hover, .orb-primary.active { filter: brightness(1.08); }
  .board-pip {
    position: absolute; top: -3px; right: -4px; min-width: 15px; height: 15px; padding: 0 3.5px;
    border-radius: 999px; border: 1.5px solid var(--color-canvas); background: var(--color-attention);
    color: #141416; font-size: 9.5px; font-weight: 700; line-height: 1; display: inline-flex;
    align-items: center; justify-content: center; font-variant-numeric: tabular-nums; pointer-events: none; z-index: 2;
  }
  .orb-companion {
    position: relative; display: inline-flex; align-items: center; justify-content: center;
    width: 28px; height: 28px; margin-left: 4px; border-radius: 999px; border: none;
    background: transparent; color: var(--color-text-2); cursor: pointer; flex-shrink: 0;
    opacity: 0; pointer-events: none; transform: translateX(-10px) scale(0.86);
    transition: opacity 130ms ease, transform 160ms cubic-bezier(0.22, 1, 0.36, 1), background 120ms ease, color 120ms ease;
  }
  .orb-companion.visible { opacity: 1; pointer-events: auto; transform: translateX(0) scale(1); }
  .orb-companion:hover, .orb-companion.active { background: var(--color-hover); color: var(--color-text); }
  .orb-companion.update-ready { color: var(--color-accent); }
  .orb-ring { position: absolute; inset: 0; width: 28px; height: 28px; transform: rotate(-90deg); pointer-events: none; }
  .ring-track { fill: none; stroke: var(--color-border); stroke-width: 2.2; }
  .ring-arc { fill: none; stroke: var(--color-accent); stroke-width: 2.2; stroke-linecap: round; transition: stroke-dashoffset 180ms ease; }
  .orb-count { font-size: 9.5px; font-weight: 700; letter-spacing: -0.02em; color: var(--color-text); font-variant-numeric: tabular-nums; }
  .orb-attention-dot { position: absolute; top: 4px; right: 4px; width: 6px; height: 6px; border-radius: 999px; background: var(--color-attention); }
  .app-menu {
    position: fixed; top: calc(var(--top-bar-height) + 6px); left: 12px; min-width: 220px;
    padding: 5px; border-radius: var(--radius-md); z-index: 130; display: flex; flex-direction: column; gap: 2px;
  }
  .app-menu-item {
    display: flex; align-items: center; gap: 10px; width: 100%; padding: 7px 10px; border: none;
    border-radius: var(--radius-sm); background: transparent; color: var(--color-text);
    font-size: 12.5px; font-weight: 500; cursor: pointer; text-align: left;
  }
  .app-menu-item:hover { background: var(--color-selected); }
  .app-menu-sep { height: 1px; margin: 4px 6px; background: var(--color-border); }
  .menu-badge {
    display: inline-flex; align-items: center; justify-content: center; min-width: 20px; height: 18px;
    padding: 0 6px; border-radius: 999px; background: var(--color-attention-bg);
    color: var(--color-attention); font-size: 11px; font-weight: 700; font-variant-numeric: tabular-nums;
  }
  .menu-kbd { font-size: 11px; color: var(--color-text-3); }
  .update-dot { width: 7px; height: 7px; border-radius: 999px; background: var(--color-accent); }
</style>
