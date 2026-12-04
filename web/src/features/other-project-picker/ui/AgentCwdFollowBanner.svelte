<script lang="ts">
  /**
   * Compact Agent CWD drift banner shown in `WorkspaceTargetStrip` when the active session's
   * agent is observed working in a different checkout and no explicit `OpenAnotherProject`
   * override is active. Adapts cleanly for the Terminal tab so running PTYs are never rekeyed
   * automatically.
   */
  import TerminalIcon from '@lucide/svelte/icons/terminal';
  import X from '@lucide/svelte/icons/x';

  import {
    folderBasename,
    type AgentCwdChange,
    type FolderViewTarget
  } from '@/entities/session';
  import type { RightPanelTabId } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { Switch } from '@/shared/ui/switch';

  interface Props {
    activeTab: RightPanelTabId;
    agentCwd?: AgentCwdChange | null;
    explicitTerminalFolder?: FolderViewTarget | null;
    sessionCheckoutLabel: string;
    isFollowing: boolean;
    autoFollow: boolean;
    canSwitchView: boolean;
    onSwitchView: () => void;
    onToggleAutoFollow: (enabled: boolean) => void;
    onPause: () => void;
    onReturnToSession: () => void;
    onDismiss: () => void;
    onOpenTerminalHere: () => void;
    onReturnTerminalToSession: () => void;
  }

  let {
    activeTab,
    agentCwd = null,
    explicitTerminalFolder = null,
    sessionCheckoutLabel,
    isFollowing,
    autoFollow,
    canSwitchView,
    onSwitchView,
    onToggleAutoFollow,
    onPause,
    onReturnToSession,
    onDismiss,
    onOpenTerminalHere,
    onReturnTerminalToSession
  }: Props = $props();

  const agentFolderName = $derived(folderBasename(agentCwd?.observedFolder, 'worktree'));
  const explicitTerminalFolderName = $derived(
    folderBasename(explicitTerminalFolder?.folder, 'worktree')
  );
  const isTerminalTab = $derived(activeTab === 'terminal');
  const subtitle = $derived.by(() => {
    if (!agentCwd) return '';
    const parts: string[] = [];
    if (agentCwd.observedBranch) parts.push(`Branch ${agentCwd.observedBranch}`);
    parts.push(agentCwd.sameRepo ? 'Same repository' : 'Different repository');
    return parts.join(' · ');
  });
</script>

{#if isTerminalTab}
  <div
    class="flex min-w-0 items-center justify-between gap-2 rounded-lg border border-[color-mix(in_srgb,var(--color-info,#3b82f6)_30%,transparent)] bg-[color-mix(in_srgb,var(--color-info,#3b82f6)_10%,transparent)] px-2.5 py-1.5"
    data-testid="agent-cwd-terminal-banner"
  >
    <div class="flex min-w-0 items-center gap-1.5 text-[11.5px] text-foreground">
      <TerminalIcon
        class="size-3.5 shrink-0 text-[var(--color-info,#60a5fa)]"
        aria-hidden="true"
      />
      <span class="min-w-0 truncate">
        {#if explicitTerminalFolder}
          Shell in <strong class="font-medium">{explicitTerminalFolderName}</strong>
        {:else}
          Shell kept alive in <strong class="font-medium">{sessionCheckoutLabel}</strong>
        {/if}
      </span>
    </div>

    <div class="flex shrink-0 items-center gap-1">
      {#if explicitTerminalFolder}
        <Button
          size="xs"
          variant="secondary"
          class="h-6 px-2 text-[11.5px]"
          data-testid="agent-cwd-terminal-return"
          onclick={onReturnTerminalToSession}
        >
          Return to {sessionCheckoutLabel}
        </Button>
      {:else if agentCwd}
        <Button
          size="xs"
          variant="secondary"
          class="h-6 px-2 text-[11.5px]"
          disabled={!canSwitchView}
          title={canSwitchView
            ? `Open a separate shell in ${agentCwd.observedFolder ?? agentFolderName} without closing the session shell`
            : 'Add this folder as a project to open a FolderView shell here.'}
          data-testid="agent-cwd-open-shell"
          onclick={onOpenTerminalHere}
        >
          Open shell in {agentFolderName}
        </Button>
        <button
          type="button"
          class="inline-flex size-5 items-center justify-center rounded text-muted-foreground hover:bg-secondary/70 hover:text-foreground"
          aria-label="Dismiss agent folder notice"
          data-testid="agent-cwd-dismiss"
          onclick={onDismiss}
        >
          <X class="size-3" aria-hidden="true" />
        </button>
      {/if}
    </div>
  </div>
{:else if isFollowing && agentCwd}
  <div
    class="flex min-w-0 flex-wrap items-center justify-between gap-1.5 rounded-lg border border-[color-mix(in_srgb,var(--color-info,#3b82f6)_35%,transparent)] bg-[color-mix(in_srgb,var(--color-info,#3b82f6)_11%,transparent)] px-2.5 py-1.5"
    data-testid="agent-cwd-following-banner"
  >
    <div class="flex min-w-0 items-center gap-1.5 text-[12px] text-foreground">
      <span class="size-1.5 shrink-0 rounded-full bg-[var(--color-info,#60a5fa)]"></span>
      <span class="min-w-0 truncate">
        Following agent in <strong class="font-medium">{agentFolderName}</strong>
      </span>
    </div>

    <div class="flex shrink-0 items-center gap-1">
      <Button
        size="xs"
        variant="ghost"
        class="h-6 px-2 text-[11.5px]"
        data-testid="agent-cwd-pause"
        onclick={onPause}
      >
        Pause
      </Button>
      <Button
        size="xs"
        variant="secondary"
        class="h-6 px-2 text-[11.5px]"
        data-testid="agent-cwd-return"
        onclick={onReturnToSession}
      >
        Return to {sessionCheckoutLabel}
      </Button>
    </div>
  </div>
{:else if agentCwd}
  <div
    class="flex min-w-0 flex-col gap-2 rounded-lg border border-[color-mix(in_srgb,var(--color-info,#3b82f6)_35%,transparent)] bg-[color-mix(in_srgb,var(--color-info,#3b82f6)_10%,transparent)] p-2.5"
    data-testid="agent-cwd-follow-banner"
  >
    <div class="flex min-w-0 items-start justify-between gap-2">
      <div class="flex min-w-0 flex-col gap-0.5">
        <div class="flex min-w-0 items-center gap-1.5 text-[12px] font-semibold text-foreground">
          <span class="size-1.5 shrink-0 rounded-full bg-[var(--color-info,#60a5fa)]"></span>
          <span class="min-w-0 truncate">Agent is working in {agentFolderName}</span>
        </div>
        <span class="pl-3 text-[11.5px] leading-snug text-muted-foreground">{subtitle}</span>
      </div>
      <button
        type="button"
        class="inline-flex size-5 shrink-0 items-center justify-center rounded text-muted-foreground hover:bg-secondary/70 hover:text-foreground"
        aria-label="Dismiss agent folder notice"
        data-testid="agent-cwd-dismiss"
        onclick={onDismiss}
      >
        <X class="size-3.5" aria-hidden="true" />
      </button>
    </div>

    <div class="flex min-w-0 flex-wrap items-center justify-between gap-2">
      <Button
        size="xs"
        variant="secondary"
        class="h-6 border border-[color-mix(in_srgb,var(--color-info,#3b82f6)_45%,transparent)] bg-[color-mix(in_srgb,var(--color-info,#3b82f6)_16%,transparent)] px-2.5 text-[11.5px] font-medium text-foreground hover:bg-[color-mix(in_srgb,var(--color-info,#3b82f6)_24%,transparent)]"
        disabled={!canSwitchView}
        title={canSwitchView
          ? `Inspect ${agentCwd.observedFolder ?? agentFolderName} in the right panel`
          : 'Add this folder as a project to follow it in the right panel.'}
        data-testid="agent-cwd-switch-view"
        onclick={onSwitchView}
      >
        Switch view
      </Button>

      <label class="flex shrink-0 cursor-pointer items-center gap-1.5 text-[11.5px] text-muted-foreground">
        <span>Follow automatically</span>
        <Switch
          size="sm"
          checked={autoFollow}
          onCheckedChange={onToggleAutoFollow}
          data-testid="agent-cwd-auto-follow-toggle"
        />
      </label>
    </div>
  </div>
{/if}
