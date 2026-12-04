<script lang="ts">
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import type { GitPanelState, GitRepositoryService } from '@/entities/git-repository';
  import { cn } from '@/shared/lib';
  import { buttonVariants } from '@/shared/ui/button';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import {
    sourceControlPublishAction,
    sourceControlRemoteActions,
    type SourceControlRemoteActionId
  } from '../model/sourceControlPanelActions';

  interface Props {
    panel: GitPanelState;
    service: GitRepositoryService;
    folder: string;
    canChange: boolean;
    cannotChangeReason: string;
    busy: boolean;
    refreshReason: string | null;
    discardAllReason: string | null;
    addRemoteReason: string | null;
    onDiscardAll: () => void;
    onOpenAddRemote: () => void;
  }

  let {
    panel,
    service,
    folder,
    canChange,
    cannotChangeReason,
    busy,
    refreshReason,
    discardAllReason,
    addRemoteReason,
    onDiscardAll,
    onOpenAddRemote
  }: Props = $props();

  type PublishTarget = {
    targetKey: string;
    branch: string;
    remotes: string[] | null;
    error: string;
  };

  let menuOpen = $state(false);
  let publishTarget = $state.raw<PublishTarget | null>(null);
  let remotesRead = new AbortController();
  $effect(() => () => remotesRead.abort());

  const remoteActions = $derived(
    sourceControlRemoteActions(panel.status, folder, {
      canWrite: canChange,
      readOnlyReason: cannotChangeReason,
      busy,
      remotes: publishTarget?.targetKey === panel.targetKey ? publishTarget.remotes : null
    })
  );

  const publishAction = $derived(
    sourceControlPublishAction(panel.status, folder, {
      canWrite: canChange,
      readOnlyReason: cannotChangeReason,
      busy,
      remotes: publishTarget?.targetKey === panel.targetKey ? publishTarget.remotes : null
    })
  );

  const publishReason = $derived.by(() => {
    if (!publishTarget) return null;
    if (panel.targetKey !== publishTarget.targetKey || panel.status?.branch !== publishTarget.branch) {
      return 'The branch changed. Reopen this menu to publish it.';
    }
    if (!publishAction.enabled) return publishAction.disabledReason;
    if (publishTarget.error) return publishTarget.error;
    if (publishTarget.remotes === null) return 'Reading this repository’s remotes…';
    if (publishTarget.remotes.length === 0) {
      return 'This repository has no configured remote. Add one before publishing.';
    }
    return null;
  });

  function moreMenuOpenChange(open: boolean): void {
    menuOpen = open;
    remotesRead.abort();
    const branch = panel.status?.branch;
    if (!open || panel.status?.hasUpstream) {
      publishTarget = null;
      return;
    }
    const target: PublishTarget = {
      targetKey: panel.targetKey,
      branch: branch ?? '',
      remotes: null,
      error: ''
    };
    publishTarget = target;
    remotesRead = new AbortController();
    void readPublishRemotes(target, remotesRead.signal);
  }

  async function readPublishRemotes(target: PublishTarget, signal: AbortSignal): Promise<void> {
    try {
      const list = await service.listBranches(signal);
      if (!signal.aborted) publishTarget = { ...target, remotes: list?.remotes ?? [] };
    } catch (error) {
      if (!signal.aborted) {
        publishTarget = {
          ...target,
          remotes: [],
          error: error instanceof Error ? error.message : String(error)
        };
      }
    }
  }

  function runRemote(id: SourceControlRemoteActionId): void {
    service.runRemoteAction(id);
  }

  function publish(remote: string): void {
    const target = publishTarget;
    if (!target || publishReason !== null || !target.remotes?.includes(remote)) return;
    service.publishBranch(target.targetKey, target.branch, remote);
  }
</script>

{#if menuOpen}
  <DropdownMenu.Portal>
    <div
      class="dismiss-backdrop z-[249]"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        moreMenuOpenChange(false);
      }}
    ></div>
  </DropdownMenu.Portal>
{/if}

{#snippet menuAction(testId: string, label: string, reason: string | null, onSelect: () => void)}
  <DropdownMenu.Item
    data-testid={testId}
    disabled={reason !== null}
    class="data-disabled:opacity-100"
    {onSelect}
  >
    <span class="flex min-w-0 flex-col">
      <span class="group-data-disabled/dropdown-menu-item:opacity-50">{label}</span>
      {#if reason !== null}
        <span class="text-sm text-muted-foreground">{reason}</span>
      {/if}
    </span>
  </DropdownMenu.Item>
{/snippet}

<DropdownMenu.Root open={menuOpen} onOpenChange={moreMenuOpenChange}>
  <DropdownMenu.Trigger
    class={cn(buttonVariants({ variant: 'ghost', size: 'icon-sm' }), 'rounded-full')}
    aria-label="More source-control actions"
    data-testid="source-control-more-actions"
  >
    <Ellipsis aria-hidden="true" />
  </DropdownMenu.Trigger>
  <DropdownMenu.Content align="end" class="z-[250] w-auto max-w-72" data-occludes-chat="">
    {@render menuAction('source-control-refresh', 'Refresh', refreshReason, () => void service.refresh())}
    {@render menuAction('source-control-discard-all', 'Discard all…', discardAllReason, onDiscardAll)}
    <DropdownMenu.Separator />
    {#each remoteActions as item (item.id)}
      {@render menuAction(`source-control-remote-${item.id}`, item.label, item.disabledReason, () =>
        runRemote(item.id)
      )}
    {/each}
    {#if publishTarget}
      {@const remotes = publishTarget.remotes ?? []}
      {#if publishReason === null && remotes.length > 1}
        <DropdownMenu.Sub>
          <DropdownMenu.SubTrigger data-testid="source-control-publish">
            Publish to
          </DropdownMenu.SubTrigger>
          <DropdownMenu.SubContent side="left">
            {#each remotes as remote (remote)}
              <DropdownMenu.Item onSelect={() => publish(remote)}>{remote}</DropdownMenu.Item>
            {/each}
          </DropdownMenu.SubContent>
        </DropdownMenu.Sub>
      {:else}
        {@const label = publishReason === null ? `Publish to ${remotes[0]}` : 'Publish branch'}
        {@render menuAction('source-control-publish', label, publishReason, () =>
          publish(remotes[0])
        )}
      {/if}
    {/if}
    <DropdownMenu.Separator />
    {@render menuAction('source-control-add-remote', 'Add remote…', addRemoteReason, onOpenAddRemote)}
  </DropdownMenu.Content>
</DropdownMenu.Root>
