<script lang="ts">
  /**
   * WorktreesPanel.svelte — the Worktrees tab of the right column.
   * Verbatim 1:1 port of mac-command-bar/tauri-svelte-preview/src/lib/shell/panels/worktrees/WorktreesPanel.svelte.
   */
  import FolderGit2 from '@lucide/svelte/icons/folder-git-2';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Search from '@lucide/svelte/icons/search';

  import { presentError } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { IconButton } from '@/shared/ui/icon-button';
  import { Input } from '@/shared/ui/input';
  import { PanelHeader } from '@/shared/ui/panel-header';
  import { ScrollArea } from '@/shared/ui/scroll-area';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    inspectWorktreeWithHelper,
    startWorktreeAgentSession
  } from '../api/worktreesPageSocket';
  import {
    describeWorktreeAgentQuestion,
    worktreeAgentActions,
    worktreeAgentPrompt,
    worktreeInspectFacts,
    type WorktreeAgentActionId,
    type WorktreeSessionActionId
  } from '../model/worktreeAgentPrompts';
  import { clearWorktreeEntry, refreshWorktrees } from '../model/worktreeManagerActions';
  import {
    buildWorktreeManagerRows,
    filterWorktreeRows,
    primaryCheckoutPath,
    summarizeWorktreeManager,
    type WorktreeManagerRow
  } from '../model/worktreeManagerRows';
  import { toggleWorktreeDetail, worktreeManager } from '../model/worktreeManagerStore.svelte';
  import {
    describeRemovalQuestion,
    otherFolderGoneBranches
  } from '../model/worktreeRemovalQuestions';

  import ConfirmWorktreeDialog from './ConfirmWorktreeDialog.svelte';
  import WorktreeDetail from './WorktreeDetail.svelte';
  import WorktreeRow from './WorktreeRow.svelte';

  let asking = $state<
    | { kind: 'clear'; row: WorktreeManagerRow }
    | { kind: 'agent'; row: WorktreeManagerRow; action: WorktreeSessionActionId }
    | null
  >(null);

  let starting = $state('');
  let startedMessage = $state('');
  let startError = $state('');

  let inspecting = $state('');
  let inspected = $state<Record<string, { text: string; failed: boolean }>>({});

  const HELPER_OFF = 'No key — utility model off';

  const rows = $derived(
    buildWorktreeManagerRows({
      worktrees: worktreeManager.worktrees,
      repositories: worktreeManager.repositories,
      sessions: worktreeManager.sessions,
      primaryPath: worktreeManager.root
    })
  );
  const shown = $derived(filterWorktreeRows(rows, worktreeManager.filter));
  const summary = $derived(summarizeWorktreeManager(rows));
  const panelBusy = $derived(worktreeManager.busyAction !== '' || starting !== '');
  const hiddenByFilter = $derived(rows.length - shown.length);
  const primaryPath = $derived(
    primaryCheckoutPath(worktreeManager.worktrees, worktreeManager.root)
  );

  const question = $derived(
    asking === null
      ? null
      : asking.kind === 'clear'
        ? describeRemovalQuestion(asking.row, {
            kind: 'clear',
            pruneSingleRow: worktreeManager.pruneSingleRowSupport,
            otherFolderGoneBranches: otherFolderGoneBranches(rows, asking.row)
          })
        : describeWorktreeAgentQuestion(asking.action, asking.row)
  );

  function actionsFor(row: WorktreeManagerRow) {
    return worktreeAgentActions(row);
  }

  function act(row: WorktreeManagerRow, id: WorktreeAgentActionId): void {
    if (id === 'inspect') {
      void inspect(row);
      return;
    }
    const action = worktreeAgentActions(row).find((entry) => entry.id === id);
    if (!action || !action.enabled) return;
    asking = { kind: 'agent', row, action: id };
  }

  async function inspect(row: WorktreeManagerRow): Promise<void> {
    if (inspecting !== '') return;
    if (worktreeManager.selectedPath !== row.path) toggleWorktreeDetail(row.path);
    inspecting = row.path;
    try {
      const answer = await inspectWorktreeWithHelper(worktreeInspectFacts(row), {
        target: worktreeManager.target
      });
      inspected = {
        ...inspected,
        [row.path]: {
          text: answer.trim() || 'The utility model had nothing to say about this worktree.',
          failed: false
        }
      };
    } catch (error) {
      const sentence = presentError(error).summary;
      inspected = {
        ...inspected,
        [row.path]: {
          text:
            sentence === HELPER_OFF
              ? 'Utility model unavailable — choose a helper provider in Settings → Utility model'
              : sentence,
          failed: true
        }
      };
    } finally {
      inspecting = '';
    }
  }

  async function startFor(row: WorktreeManagerRow, id: WorktreeSessionActionId): Promise<void> {
    startedMessage = '';
    startError = '';
    starting = row.path;
    try {
      const request = worktreeAgentPrompt(id, row, primaryPath || null);
      const ownedId = await startWorktreeAgentSession(request, {
        target: worktreeManager.target
      });
      if (ownedId) {
        startedMessage = `Started “${request.title}”. Watch it in the sessions list — it reports before it changes anything.`;
      } else {
        startError = 'No session could be started here. Sessions only start in the desktop app.';
      }
    } catch (error) {
      startError = `The session did not start: ${presentError(error).summary}`;
    } finally {
      starting = '';
    }
  }

  function confirmAsked(): void {
    const open = asking;
    asking = null;
    if (!open) return;
    if (open.kind === 'clear') void clearWorktreeEntry(open.row.path, open.row.branch);
    else void startFor(open.row, open.action);
  }
</script>

<div class="flex h-full w-full min-w-0 flex-col text-foreground" data-testid="worktrees-panel">
  <PanelHeader
    title={worktreeManager.projectName || 'Worktrees'}
    count={worktreeManager.activated ? rows.length : null}
  >
    {#snippet actions()}
      <IconButton
        label={worktreeManager.loading ? 'Reading the worktrees…' : 'Read the worktrees again'}
        disabled={!worktreeManager.activated || worktreeManager.loading}
        onclick={() => void refreshWorktrees()}
      >
        {#if worktreeManager.loading}<WorkingSpinner />{:else}<RefreshCw aria-hidden="true" />{/if}
      </IconButton>
    {/snippet}
    {#if worktreeManager.projectName}{worktreeManager.projectName}{' · '}{/if}{worktreeManager.activated
      ? summary
      : 'Not looked yet'}
  </PanelHeader>

  {#if !worktreeManager.activated}
    <EmptyState
      title="No repository picked yet"
      body="Pick a session and this shows the worktrees of the repository it belongs to."
    >
      {#snippet icon()}<FolderGit2 aria-hidden="true" />{/snippet}
    </EmptyState>
  {:else if worktreeManager.unavailableReason}
    <EmptyState title="Nothing to show" body={worktreeManager.unavailableReason}>
      {#snippet icon()}<FolderGit2 aria-hidden="true" />{/snippet}
    </EmptyState>
  {:else if worktreeManager.error}
    <div class="flex flex-col items-start gap-2 px-(--space-4) py-(--space-3)">
      <p class="m-0 text-(length:--text-body) leading-normal text-[var(--color-bad)]">
        {worktreeManager.error}
      </p>
      <IconButton label="Try reading the worktrees again" onclick={() => void refreshWorktrees()}>
        <RefreshCw aria-hidden="true" />
      </IconButton>
    </div>
  {:else}
    <div class="relative shrink-0 px-2 pb-2">
      <Search
        class="pointer-events-none absolute top-1/2 left-5.5 size-4 -translate-y-[calc(50%+4px)] text-muted-foreground"
        aria-hidden="true"
      />
      <Input
        class="h-8 rounded-full border-transparent bg-muted dark:bg-muted pl-8 text-(length:--text-body)"
        placeholder="Filter by branch, task, or folder"
        autocomplete="off"
        spellcheck="false"
        bind:value={worktreeManager.filter}
      />
    </div>

    {#if worktreeManager.actionError || startError}
      <p
        class="m-0 px-(--space-4) pb-(--space-3) text-(length:--text-quiet) leading-normal text-[var(--color-bad)]"
      >
        {worktreeManager.actionError || startError}
      </p>
    {:else if worktreeManager.actionMessage || startedMessage}
      <p
        class="m-0 px-(--space-4) pb-(--space-3) text-(length:--text-quiet) leading-normal text-muted-foreground"
      >
        {worktreeManager.actionMessage || startedMessage}
      </p>
    {/if}

    <ScrollArea class="min-h-0 flex-1">
      <div class="px-(--space-3) pb-(--space-4)">
        {#if rows.length === 0}
          <EmptyState
            title={worktreeManager.loading ? 'Looking for worktrees…' : 'Only the main checkout'}
            body={worktreeManager.loading
              ? 'Reading this repository now.'
              : 'This repository has no worktrees beside its main checkout. One appears here as soon as you create it.'}
          >
            {#snippet icon()}<FolderGit2 aria-hidden="true" />{/snippet}
          </EmptyState>
        {:else}
          <ul class="m-0 flex list-none flex-col gap-1 p-0">
            {#each shown as row (row.path)}
              {@const agentActions = actionsFor(row)}
              <WorktreeRow
                {row}
                {agentActions}
                {panelBusy}
                expanded={worktreeManager.selectedPath === row.path}
                busy={starting === row.path}
                onToggle={() => toggleWorktreeDetail(row.path)}
                onAction={(id) => act(row, id)}
                onAskClear={() => (asking = { kind: 'clear', row })}
              >
                {#snippet detail()}
                  <WorktreeDetail
                    {row}
                    actions={agentActions}
                    {panelBusy}
                    busy={starting === row.path}
                    inspecting={inspecting === row.path}
                    inspectMessage={inspected[row.path]?.text ?? ''}
                    inspectFailed={inspected[row.path]?.failed ?? false}
                    onAction={(id) => act(row, id)}
                    onOpenSession={(id) => workbenchNavigationStore.jumpToSession({ id })}
                  />
                {/snippet}
              </WorktreeRow>
            {/each}
          </ul>
          {#if hiddenByFilter > 0}
            <p
              class="m-0 px-(--space-2) pt-(--space-3) text-(length:--text-quiet) leading-normal text-muted-foreground"
            >
              {hiddenByFilter}
              {hiddenByFilter === 1 ? 'worktree is' : 'worktrees are'} hidden by the filter.
            </p>
          {/if}
        {/if}
      </div>
    </ScrollArea>
  {/if}
</div>

<ConfirmWorktreeDialog
  {question}
  folderName={asking?.row.folderName ?? ''}
  open={asking !== null}
  onOpenChange={(open) => {
    if (!open) asking = null;
  }}
  onConfirm={confirmAsked}
/>
