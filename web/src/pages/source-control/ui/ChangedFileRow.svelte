<script lang="ts">
  import FileSymlink from '@lucide/svelte/icons/file-symlink';
  import Minus from '@lucide/svelte/icons/minus';
  import Plus from '@lucide/svelte/icons/plus';
  import Undo2 from '@lucide/svelte/icons/undo-2';
  import {
    absolutePathWithin,
    describeGitFileChange,
    gitCommitFilesService,
    gitFileTitle,
    gitPanel,
    gitRepositoryService,
    splitRepositoryPath,
    type GitWorkingFile
  } from '@/entities/git-repository';
  import { revealPathInHost } from '@/shared/api';
  import { workbenchNavigationStore } from '@/shared/routing';
  import * as ContextMenu from '@/shared/ui/context-menu';
  import { FileIcon } from '@/shared/ui/file-icon';
  import { HoverActionButton } from '@/shared/ui/hover-actions';
  import { ListRow } from '@/shared/ui/list-row';
  import {
    sourceControlFileActions,
    type SourceControlFileActionId
  } from '../model/sourceControlFileMenu';

  interface Props {
    file: GitWorkingFile;
    root: string;
    selected?: boolean;
    canWrite: boolean;
    readOnlyReason: string;
    busy: boolean;
    canOpenInEditor?: boolean;
    isRemote?: boolean;
    onStage(file: GitWorkingFile): void;
    onUnstage(file: GitWorkingFile): void;
    onRequestDiscard(file: GitWorkingFile): void;
    onActionError?(message: string): void;
  }
  let {
    file,
    root,
    selected = false,
    canWrite,
    readOnlyReason,
    busy,
    canOpenInEditor = true,
    isRemote = false,
    onStage,
    onUnstage,
    onRequestDiscard,
    onActionError
  }: Props = $props();

  const parts = $derived(splitRepositoryPath(file.relativePath));
  const actions = $derived(
    sourceControlFileActions(file, root, {
      canWrite,
      readOnlyReason,
      busy,
      canOpenInEditor,
      isRemote
    })
  );
  const absolutePath = $derived(root === '' ? '' : absolutePathWithin(root, file.relativePath));

  function actionById(id: SourceControlFileActionId) {
    return actions.find((entry) => entry.id === id);
  }

  const stageAction = $derived(actionById('stage'));
  const unstageAction = $derived(actionById('unstage'));
  const discardAction = $derived(actionById('discard'));
  const openAction = $derived(actionById('open-in-editor'));
  const stageDirection = $derived(stageAction?.enabled ? 'stage' : 'unstage');

  function hint(action: { label: string; enabled: boolean; disabledReason: string | null }): string {
    return action.enabled
      ? `${action.label} — ${parts.name}`
      : (action.disabledReason ?? action.label);
  }

  const badgeTone = $derived.by(() => {
    if (file.badge === 'A' || file.badge === '?') return 'text-[var(--color-good)]';
    if (file.badge === 'D' || file.badge === 'U') return 'text-[var(--color-bad)]';
    if (file.badge === 'R' || file.badge === 'C') return 'text-[var(--color-accent)]';
    return 'text-[var(--color-attention)]';
  });

  const changeWord = $derived.by(() => {
    const { indexStatus, worktreeStatus } = file;
    if (indexStatus && worktreeStatus && indexStatus !== worktreeStatus) {
      return `${indexStatus} + ${worktreeStatus}`;
    }
    return file.badge === '' ? describeGitFileChange(file) : '';
  });

  async function copy(text: string): Promise<void> {
    if (typeof navigator === 'undefined' || !navigator.clipboard) return;
    try {
      await navigator.clipboard.writeText(text);
    } catch {
      // Clipboard permission denied or unavailable.
    }
  }

  function showChanges(): void {
    if (root === '' && !gitPanel.target) return;
    gitCommitFilesService.clearSelection();
    void gitRepositoryService.selectFile(file, 'compact');
    workbenchNavigationStore.openDiff({ target: gitPanel.target });
  }

  async function revealInFinder(): Promise<void> {
    onActionError?.('');
    try {
      await revealPathInHost(absolutePath, {
        machine: isRemote ? (gitPanel.target?.machine ?? 'remote') : 'local'
      });
    } catch (error) {
      onActionError?.(error instanceof Error ? error.message : String(error));
    }
  }

  function run(id: SourceControlFileActionId): void {
    if (id === 'view') showChanges();
    else if (id === 'stage') onStage(file);
    else if (id === 'unstage') onUnstage(file);
    else if (id === 'discard') onRequestDiscard(file);
    else if (id === 'copy-path') void copy(absolutePath);
    else if (id === 'copy-relative-path') void copy(file.relativePath);
    else if (id === 'open-in-editor') {
      workbenchNavigationStore.openFile({ target: gitPanel.target, path: file.relativePath });
    } else if (id === 'reveal-in-finder') {
      void revealInFinder();
    }
  }

  let menuOpen = $state(false);
  let hot = $state(false);
</script>

{#if menuOpen}
  <ContextMenu.Portal>
    <div
      class="dismiss-backdrop z-[249]"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        menuOpen = false;
      }}
    ></div>
  </ContextMenu.Portal>
{/if}

<ContextMenu.Root bind:open={menuOpen}>
  <ContextMenu.Trigger>
    {#snippet child({ props })}
      <div
        {...props}
        class="min-w-0"
        onpointerenter={() => (hot = true)}
        onpointerleave={(event) => (hot = event.currentTarget.contains(document.activeElement))}
        onfocusin={() => (hot = true)}
        onfocusout={(event) =>
          (hot = event.currentTarget.contains(event.relatedTarget as Node | null))}
      >
        <ListRow
          {selected}
          onclick={showChanges}
          actionsLabel="File actions"
          data-testid={`source-control-file-${file.relativePath}`}
          class="min-w-0"
        >
          <span
            class={`w-3 shrink-0 text-center font-mono text-sm leading-none ${badgeTone}`}
            aria-hidden="true">{file.badge}</span
          >
          <FileIcon fileName={parts.name} size={14} />
          <span class="min-w-0 flex-1 truncate" title={gitFileTitle(file)}>
            {parts.name}
            {#if parts.folder !== ''}
              <span class="text-sm text-muted-foreground">{parts.folder}</span>
            {/if}
          </span>
          {#if changeWord !== ''}
            <span
              class="shrink-0 text-sm text-muted-foreground transition-opacity group-hover:opacity-0 group-focus-within:opacity-0"
            >
              {changeWord}
            </span>
          {/if}

          {#snippet actions()}
            {#if hot}
              {#if stageDirection === 'stage' && stageAction}
                <HoverActionButton
                  label={hint(stageAction)}
                  disabled={!stageAction.enabled}
                  onclick={() => run('stage')}
                >
                  <Plus aria-hidden="true" />
                </HoverActionButton>
              {:else if unstageAction}
                <HoverActionButton
                  label={hint(unstageAction)}
                  disabled={!unstageAction.enabled}
                  onclick={() => run('unstage')}
                >
                  <Minus aria-hidden="true" />
                </HoverActionButton>
              {/if}
              {#if discardAction}
                <HoverActionButton
                  label={hint(discardAction)}
                  disabled={!discardAction.enabled}
                  onclick={() => run('discard')}
                >
                  <Undo2 aria-hidden="true" />
                </HoverActionButton>
              {/if}
              {#if openAction}
                <HoverActionButton
                  label={hint(openAction)}
                  disabled={!openAction.enabled}
                  onclick={() => run('open-in-editor')}
                >
                  <FileSymlink aria-hidden="true" />
                </HoverActionButton>
              {/if}
            {/if}
          {/snippet}
        </ListRow>
      </div>
    {/snippet}
  </ContextMenu.Trigger>

  {#if menuOpen}
    <ContextMenu.Content class="z-[250] w-[220px]" aria-label="File actions" preventScroll={false}>
      {#each actions as item (item.id)}
        <ContextMenu.Item
          data-testid={`source-control-file-menu-${item.id}`}
          disabled={!item.enabled}
          title={item.enabled ? undefined : (item.disabledReason ?? undefined)}
          onSelect={() => run(item.id)}
        >
          {item.label}
        </ContextMenu.Item>
      {/each}
    </ContextMenu.Content>
  {/if}
</ContextMenu.Root>
