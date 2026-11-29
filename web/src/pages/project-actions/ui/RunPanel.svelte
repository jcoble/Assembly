<script lang="ts">
  /**
   * RunPanel.svelte — the Run tab of the right column.
   *
   * The project's saved actions: the commands you keep starting, each with the
   * shortcut that starts it, the page it serves, and what it is doing right
   * now.
   *
   * NOTHING POLLS: output watches subscribe to `.NET` `/socket/terminal` while
   * this tab is visible and dispose cleanly the moment it is hidden or unmounted.
   */
  import { untrack } from 'svelte';
  import Plus from '@lucide/svelte/icons/plus';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Play from '@lucide/svelte/icons/play';

  import { workbenchNavigationStore } from '@/shared/routing';
  import * as AlertDialog from '@/shared/ui/alert-dialog';
  import { Button } from '@/shared/ui/button';
  import * as Card from '@/shared/ui/card';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { IconButton } from '@/shared/ui/icon-button';
  import { PanelHeader } from '@/shared/ui/panel-header';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  import { matchKeybinding } from '../model/keybindingCapture.ts';
  import type { ProjectActionDefinition, ProjectActionRow } from '../model/projectActionDefinitions';
  import { watchProjectActionOutput, type RunOutputWatch } from '../model/projectActionOutputWatch';
  import { projectActionsStore } from '../model/projectActionsStore.svelte';

  import AddActionDialog from './AddActionDialog.svelte';
  import RunActionRow from './RunActionRow.svelte';
  import RunningProcessRow from './RunningProcessRow.svelte';

  interface Props {
    /** True while this is the tab on screen. */
    visible: boolean;
    /** The active session's working folder, or '' when nothing is selected. */
    root: string;
    /** The active session's id, or null. Unused: actions belong to the project. */
    ownedId: string | null;
  }
  let { visible, root }: Props = $props();

  const cardClass = 'gap-2 bg-foreground/8';

  /** The dialog, referred to by the one method this panel calls on it. */
  let dialog = $state<{
    openFor: (action: ProjectActionDefinition | null, defaultFolder?: string) => void;
  } | null>(null);
  let dialogOpen = $state(false);

  /** The action whose removal is being confirmed, or `null`. */
  let removing = $state<ProjectActionDefinition | null>(null);
  const removeOpen = $derived(removing !== null);

  /** The last lines each running action printed, by terminal/session id. */
  let tails = $state<Record<string, string[]>>({});

  const rows = $derived(projectActionsStore.rows);
  const running = $derived(projectActionsStore.running);

  /** The folder a new action starts in: the project the shell is on. */
  const folder = $derived((projectActionsStore.activeRoot ?? root ?? '').trim());
  const rootAvailable = $derived(root.trim().length > 0);

  /**
   * The sessions to follow, as one string, so the watch below is rebuilt when
   * the set of running actions changes and NOT every time a port is re-read.
   */
  const watchedSessions = $derived(
    running
      .map((row) => row.ownedId)
      .filter((id): id is string => id !== null)
      .join(' ')
  );

  /**
   * Which actions a shortcut may start: this project's first, then the rest.
   */
  const shortcutOrder = $derived([
    ...rows.map((row) => row.definition),
    ...projectActionsStore.definitions.filter(
      (definition) => !rows.some((row) => row.definition.id === definition.id)
    )
  ]);

  /**
   * Follow the output of everything that is running, while the tab is on
   * screen. Closing the tab stops the subscription — no timers, no polling.
   */
  $effect(() => {
    const sessions = watchedSessions.split(' ').filter((id) => id !== '');
    if (!visible || sessions.length === 0) return;
    return untrack(() => {
      let watch: RunOutputWatch | null = null;
      const owner = { active: true };
      void startRunOutputWatch(owner, sessions, (handle) => {
        watch = handle;
      });
      return () => {
        owner.active = false;
        watch?.stop();
        for (const id of sessions) {
          delete tails[id];
        }
      };
    });
  });

  async function startRunOutputWatch(
    owner: { active: boolean },
    sessions: string[],
    rememberWatch: (handle: RunOutputWatch) => void
  ): Promise<void> {
    try {
      const handle = await watchProjectActionOutput(
        sessions,
        (sessionOwnedId, tail) => {
          if (owner.active && sessions.includes(sessionOwnedId)) {
            tails[sessionOwnedId] = tail;
          }
        },
        (sessionOwnedId, exitCode) => {
          if (owner.active) {
            void projectActionsStore.recordExit(sessionOwnedId, { exitCode, signal: null });
          }
        }
      );
      rememberWatch(handle);
      if (!owner.active) handle.stop();
    } catch {
      // The watch is opportunistic; run state is still rendered from projectActionsStore.
    }
  }

  function openPreviewUrl(url: string): void {
    const clean = url.trim();
    if (!clean) return;
    workbenchNavigationStore.openSecondaryTab('web-browser', clean, { url: clean });
  }

  /** Start an action, and show its page when it was set up to do that. */
  async function run(definition: ProjectActionDefinition): Promise<void> {
    if (!rootAvailable && definition.cwd.trim() === '') return;
    await projectActionsStore.startAction(definition.id);
    const url = (definition.previewUrl ?? '').trim();
    if (definition.openPreviewOnRun === true && url) openPreviewUrl(url);
  }

  /** Stop an action, then start it again with whatever it is saved as now. */
  async function restart(row: ProjectActionRow): Promise<void> {
    await projectActionsStore.stopAction(row.definition.id);
    await run(row.definition);
  }

  async function confirmRemoval(): Promise<void> {
    if (!removing) return;
    await projectActionsStore.removeAction(removing.id);
    removing = null;
  }

  /** True when the keypress belongs to something the reader is typing into. */
  function isTyping(target: EventTarget | null): boolean {
    if (!(target instanceof HTMLElement)) return false;
    if (target.isContentEditable) return true;
    const tag = target.tagName;
    return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || tag === 'BUTTON';
  }

  /**
   * A saved shortcut starts its action from anywhere in the app — except while
   * the reader is typing, where the combination belongs to what they are typing
   * in.
   */
  function onKeydown(event: KeyboardEvent): void {
    if (dialogOpen || removeOpen || event.defaultPrevented || isTyping(event.target)) return;
    const matched = matchKeybinding(event, shortcutOrder);
    if (!matched) return;
    event.preventDefault();
    void run(matched);
  }
</script>

<svelte:window onkeydown={onKeydown} />

<div class="flex h-full min-h-0 flex-col" data-testid="project-actions-panel">
  <PanelHeader title="Run" count={rows.length}>
    {#snippet actions()}
      <IconButton
        label={projectActionsStore.loading
          ? 'Reading which ports are open…'
          : 'Look again at which ports are open'}
        disabled={projectActionsStore.loading}
        onclick={() => void projectActionsStore.refresh()}
      >
        {#if projectActionsStore.loading}<WorkingSpinner />{:else}<RefreshCw />{/if}
      </IconButton>
    {/snippet}
  </PanelHeader>

  {#if projectActionsStore.notice}
    <p
      class="flex items-start gap-2 border-b px-3 py-2 text-sm leading-snug text-[var(--color-attention)]"
    >
      <span class="min-w-0 flex-1">{projectActionsStore.notice}</span>
      <Button
        variant="ghost"
        size="xs"
        class="shrink-0 text-sm"
        onclick={() => projectActionsStore.clearNotice()}
      >
        Dismiss
      </Button>
    </p>
  {/if}

  {#if projectActionsStore.error}
    <p class="flex items-start gap-2 border-b px-3 py-2 text-sm leading-snug text-destructive">
      <span class="min-w-0 flex-1">{projectActionsStore.error}</span>
      <Button
        variant="ghost"
        size="xs"
        class="shrink-0 text-sm"
        onclick={() => void projectActionsStore.refresh()}
      >
        Try again
      </Button>
    </p>
  {/if}

  {#if projectActionsStore.unavailableReason}
    <p class="border-b px-3 py-2 text-sm leading-snug text-muted-foreground">
      {projectActionsStore.unavailableReason}
    </p>
  {/if}

  <ScrollArea class="min-h-0 flex-1">
    {#if rows.length === 0}
      <EmptyState
        title="No actions saved yet"
        body={projectActionsStore.projectName
          ? `An action is one command you keep starting in ${projectActionsStore.projectName} — the dev server, the database, the watcher. Save it once and it is a click or a shortcut away.`
          : 'An action is one command you keep starting — the dev server, the database, the watcher. Save it once and it is a click or a shortcut away.'}
      >
        {#snippet icon()}<Play />{/snippet}
        {#snippet actions()}
          <Button size="sm" class="text-[13px]" onclick={() => dialog?.openFor(null, folder)}>
            <Plus class="size-3.5" aria-hidden="true" />
            Add action
          </Button>
        {/snippet}
      </EmptyState>
    {:else}
      <div class="flex flex-col gap-2 p-3">
        <Card.Root size="sm" class={cardClass}>
          <Card.Header hasAction class="items-center">
            <Card.Title class="text-[13px] leading-tight font-semibold">Actions</Card.Title>
            <Card.Action>
              <Button
                variant="ghost"
                size="xs"
                class="text-[13px]"
                onclick={() => dialog?.openFor(null, folder)}
              >
                <Plus class="size-3.5" aria-hidden="true" />
                Add action
              </Button>
            </Card.Action>
          </Card.Header>
          <Card.Content class="px-1">
            <ul class="m-0 flex list-none flex-col gap-0.5 p-0">
              {#each rows as row (row.definition.id)}
                <li>
                  <RunActionRow
                    {row}
                    canStart={rootAvailable || row.definition.cwd.trim().length > 0}
                    busy={projectActionsStore.isBusy(row.definition.id)}
                    onRun={() => void run(row.definition)}
                    onStop={() => void projectActionsStore.stopAction(row.definition.id)}
                    onEdit={() => dialog?.openFor(row.definition)}
                    onRemove={() => (removing = row.definition)}
                    onOpenPreview={() => openPreviewUrl(row.definition.previewUrl ?? '')}
                  />
                </li>
              {/each}
            </ul>
          </Card.Content>
        </Card.Root>

        {#if running.length > 0}
          <Card.Root size="sm" class={cardClass}>
            <Card.Header>
              <Card.Title class="text-[13px] leading-tight font-semibold">Running</Card.Title>
            </Card.Header>
            <Card.Content class="flex flex-col gap-2">
              {#each running as row (row.definition.id)}
                <RunningProcessRow
                  {row}
                  canRestart={rootAvailable || row.definition.cwd.trim().length > 0}
                  tail={row.ownedId ? (tails[row.ownedId] ?? []) : []}
                  busy={projectActionsStore.isBusy(row.definition.id)}
                  onStop={() => void projectActionsStore.stopAction(row.definition.id)}
                  onRestart={() => void restart(row)}
                  onOpenSession={() => {
                    if (row.ownedId) void projectActionsStore.openActionSession(row.ownedId);
                  }}
                />
              {/each}
            </Card.Content>
          </Card.Root>
        {/if}
      </div>
    {/if}
  </ScrollArea>
</div>

<AddActionDialog bind:this={dialog} bind:open={dialogOpen} />

<AlertDialog.Root
  open={removeOpen}
  onOpenChange={(next) => {
    if (!next) removing = null;
  }}
>
  <AlertDialog.Content
    data-occludes-chat=""
    class="rounded-lg bg-background text-foreground ring-border shadow-[var(--shadow-lg)]"
  >
    <AlertDialog.Header>
      <AlertDialog.Title class="text-[14px] leading-[1.4] font-semibold">
        Forget “{removing?.name ?? ''}”?
      </AlertDialog.Title>
      <AlertDialog.Description class="text-[13px] leading-[1.5] text-muted-foreground">
        This forgets the saved command and nothing else. If it is running right now, the terminal
        keeps running and stays in your session list — you would stop it there.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer class="bg-transparent">
      <AlertDialog.Cancel size="sm" class="text-[13px]">Keep it</AlertDialog.Cancel>
      <AlertDialog.Action
        size="sm"
        variant="destructive"
        class="text-[13px]"
        onclick={confirmRemoval}
      >
        Forget it
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>
