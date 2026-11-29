<script lang="ts">
  /**
   * Editor header bar: clickable folder breadcrumbs (powered by live `.NET` `files/list`),
   * Source/Preview segmented toggle for Markdown & HTML, and More actions dropdown.
   * Split from `EditorPanel.svelte` to stay well under the 600-line file cap.
   */
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import Folder from '@lucide/svelte/icons/folder';
  import Save from '@lucide/svelte/icons/save';
  import X from '@lucide/svelte/icons/x';

  import type { FileEntryDto, FileOwnershipDto } from '@/shared/api';
  import type { WorkbenchTarget } from '@/shared/routing';
  import * as Breadcrumb from '@/shared/ui/breadcrumb';
  import { buttonVariants } from '@/shared/ui/button';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { FileIcon } from '@/shared/ui/file-icon';
  import { SegmentedControl } from '@/shared/ui/segmented-control';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { listEditorBreadcrumbEntries } from '../api/codeEditorSocket';
  import type { MarkdownView } from '../model/codeEditorMarkdownPreview';

  interface Props {
    target: WorkbenchTarget | null;
    owner: FileOwnershipDto | null;
    projectRoot: string;
    activePath: string;
    activeRelativePath: string;
    rootAvailable: boolean;
    dirty: boolean;
    hasConflict: boolean;
    readOnly: boolean;
    isMarkdown: boolean;
    isHtml: boolean;
    markdownView: MarkdownView;
    onSelectMarkdownView: (view: MarkdownView) => void;
    onOpenRelativeFile: (relativePath: string) => void;
    onSaveActiveFile: () => void;
    onCloseAllOpenEditors: () => void;
  }

  let {
    target,
    owner,
    projectRoot,
    activePath,
    activeRelativePath,
    rootAvailable,
    dirty,
    hasConflict,
    readOnly,
    isMarkdown,
    isHtml,
    markdownView,
    onSelectMarkdownView,
    onOpenRelativeFile,
    onSaveActiveFile,
    onCloseAllOpenEditors
  }: Props = $props();

  const BREADCRUMB_MENU = 'w-auto min-w-56 max-w-[min(40rem,80vw)] max-h-[60vh] overflow-y-auto animate-none!';
  const BREADCRUMB_SUBMENU = `${BREADCRUMB_MENU} next-shell z-[250]`;
  const MARKDOWN_VIEW_ITEMS = [
    { value: 'raw', label: 'Source' },
    { value: 'rendered', label: 'Preview' }
  ] as const;

  type BreadcrumbMenuLevel = {
    dir: string;
    opening: number;
    entries: FileEntryDto[] | null;
    error: string | null;
  };

  let breadcrumbChain = $state<BreadcrumbMenuLevel[]>([]);
  let breadcrumbMenuGeneration = 0;
  let breadcrumbOpenings = 0;
  let breadcrumbOwnerKey = '';
  let openRootMenuKey = $state<string | null>(null);
  let moreMenuOpen = $state(false);

  const rootLabel = $derived(
    projectRoot.replace(/\/+$/, '').split('/').filter(Boolean).at(-1) || 'Project'
  );

  type Segment = { key: string; label: string; dir: string; isFile: boolean };

  const segments = $derived.by<Segment[]>(() => {
    const cleanRel = activeRelativePath.replace(/^\/+/, '');
    if (!cleanRel) return [];
    const parts = cleanRel.split('/').filter(Boolean);
    const items: Segment[] = [{ key: '__root__', label: rootLabel, dir: '', isFile: false }];
    parts.forEach((name, idx) => {
      const joined = parts.slice(0, idx + 1).join('/');
      const isFile = idx === parts.length - 1;
      const parentDir = idx === 0 ? '' : parts.slice(0, idx).join('/');
      items.push({
        key: joined,
        label: name,
        dir: isFile ? parentDir : joined,
        isFile
      });
    });
    return items;
  });

  const hiddenSegments = $derived(segments.length > 4 ? segments.slice(1, -2) : []);

  $effect(() => {
    const key = `${projectRoot}\0${activePath}`;
    if (key === breadcrumbOwnerKey) return;
    breadcrumbOwnerKey = key;
    breadcrumbChain = [];
    openRootMenuKey = null;
    breadcrumbMenuGeneration += 1;
  });

  async function openBreadcrumbMenu(dir: string, depth: number): Promise<void> {
    if (!target || !rootAvailable) return;
    const generation = breadcrumbMenuGeneration;
    const opening = ++breadcrumbOpenings;
    breadcrumbChain = [...breadcrumbChain.slice(0, depth), { dir, opening, entries: null, error: null }];
    const stillCurrent = () =>
      generation === breadcrumbMenuGeneration && breadcrumbChain[depth]?.opening === opening;
    try {
      const entries = await listEditorBreadcrumbEntries({ target, dir, expectedOwner: owner });
      if (stillCurrent()) {
        breadcrumbChain = breadcrumbChain.map((menu, idx) =>
          idx === depth ? { dir, opening, entries, error: null } : menu
        );
      }
    } catch (error) {
      if (stillCurrent()) {
        breadcrumbChain = breadcrumbChain.map((menu, idx) =>
          idx === depth
            ? { dir, opening, entries: [], error: error instanceof Error ? error.message : String(error) }
            : menu
        );
      }
    }
  }

  function closeBreadcrumbMenu(dir: string, depth: number): void {
    if (breadcrumbChain[depth]?.dir === dir) {
      breadcrumbChain = breadcrumbChain.slice(0, depth);
    }
  }

  function closeAllMenus(): void {
    openRootMenuKey = null;
    moreMenuOpen = false;
    breadcrumbChain = [];
  }

  function handleWindowKeyDown(event: KeyboardEvent): void {
    if (event.key === 'Escape' && (openRootMenuKey !== null || moreMenuOpen)) {
      closeAllMenus();
    }
  }
</script>

<svelte:window onkeydown={handleWindowKeyDown} />

{#snippet folderEntries(dir: string, depth: number)}
  {@const menu = breadcrumbChain[depth]}
  {#if menu?.dir !== dir || menu.entries === null}
    <DropdownMenu.Item disabled><WorkingSpinner size={12} />Loading…</DropdownMenu.Item>
  {:else if menu.error}
    <DropdownMenu.Item disabled>{menu.error}</DropdownMenu.Item>
  {:else if menu.entries.every((entry) => entry.excluded)}
    <DropdownMenu.Item disabled>No files or folders</DropdownMenu.Item>
  {:else}
    {#each menu.entries.filter((entry) => !entry.excluded) as entry (entry.path)}
      {#if entry.isDirectory}
        <DropdownMenu.Sub
          onOpenChange={(open) => {
            if (open) void openBreadcrumbMenu(entry.path, depth + 1);
            else closeBreadcrumbMenu(entry.path, depth + 1);
          }}
        >
          <DropdownMenu.SubTrigger>
            <Folder class="size-[14px]" />
            <span class="truncate">{entry.name}</span>
          </DropdownMenu.SubTrigger>
          <DropdownMenu.Portal>
            <DropdownMenu.SubContent class={BREADCRUMB_SUBMENU}>
              {@render folderEntries(entry.path, depth + 1)}
            </DropdownMenu.SubContent>
          </DropdownMenu.Portal>
        </DropdownMenu.Sub>
      {:else}
        <DropdownMenu.Item
          onSelect={() => {
            closeAllMenus();
            onOpenRelativeFile(entry.path);
          }}
        >
          <FileIcon fileName={entry.name} size={14} />
          <span class="truncate">{entry.name}</span>
        </DropdownMenu.Item>
      {/if}
    {/each}
  {/if}
{/snippet}

{#if openRootMenuKey !== null || moreMenuOpen}
  <div
    class="dismiss-backdrop"
    style="z-index: 249;"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      closeAllMenus();
    }}
  ></div>
{/if}

<div class="editor-header">
  {#if segments.length > 0}
    <div class="editor-breadcrumb-row">
      <Breadcrumb.Root>
        <Breadcrumb.List class="m-0 list-none flex-nowrap gap-1 p-0 text-[13px]">
          {#each segments as segment, index (segment.key)}
            {#if hiddenSegments.includes(segment)}
              {#if segment === hiddenSegments[0]}
                <Breadcrumb.Separator class="flex shrink-0 items-center" />
                <Breadcrumb.Item class="shrink-0">
                  <DropdownMenu.Root
                    open={openRootMenuKey === '__hidden__'}
                    onOpenChange={(open) => {
                      openRootMenuKey = open ? '__hidden__' : null;
                      if (!open) breadcrumbChain = [];
                    }}
                  >
                    <DropdownMenu.Trigger class="breadcrumb-trigger" aria-label="Show hidden folders">
                      …
                    </DropdownMenu.Trigger>
                    <DropdownMenu.Content class={BREADCRUMB_MENU} align="start" onEscapeKeydown={closeAllMenus}>
                      {#each hiddenSegments as hidden (hidden.key)}
                        <DropdownMenu.Sub
                          onOpenChange={(open) => {
                            if (open) void openBreadcrumbMenu(hidden.dir, 0);
                            else closeBreadcrumbMenu(hidden.dir, 0);
                          }}
                        >
                          <DropdownMenu.SubTrigger>
                            <Folder class="size-[14px]" />
                            <span class="truncate">{hidden.label}</span>
                          </DropdownMenu.SubTrigger>
                          <DropdownMenu.Portal>
                            <DropdownMenu.SubContent class={BREADCRUMB_SUBMENU}>
                              {@render folderEntries(hidden.dir, 0)}
                            </DropdownMenu.SubContent>
                          </DropdownMenu.Portal>
                        </DropdownMenu.Sub>
                      {/each}
                    </DropdownMenu.Content>
                  </DropdownMenu.Root>
                </Breadcrumb.Item>
              {/if}
            {:else}
              {#if index > 0}<Breadcrumb.Separator class="flex shrink-0 items-center" />{/if}
              <Breadcrumb.Item
                class={index === 0
                  ? 'min-w-0 max-w-36 shrink'
                  : index === segments.length - 1
                    ? 'min-w-0 shrink'
                    : 'shrink-0'}
              >
                <DropdownMenu.Root
                  open={openRootMenuKey === segment.key}
                  onOpenChange={(open) => {
                    openRootMenuKey = open ? segment.key : null;
                    if (open) void openBreadcrumbMenu(segment.dir, 0);
                    else closeBreadcrumbMenu(segment.dir, 0);
                  }}
                >
                  <DropdownMenu.Trigger
                    class="breadcrumb-trigger"
                    aria-label={`Browse ${segment.label}`}
                  >
                    {segment.label}
                  </DropdownMenu.Trigger>
                  <DropdownMenu.Content class={BREADCRUMB_MENU} align="start" onEscapeKeydown={closeAllMenus}>
                    {@render folderEntries(segment.dir, 0)}
                  </DropdownMenu.Content>
                </DropdownMenu.Root>
              </Breadcrumb.Item>
            {/if}
          {/each}
        </Breadcrumb.List>
      </Breadcrumb.Root>
    </div>
  {/if}

  <div class="editor-controls">
    {#if isMarkdown || isHtml}
      <span data-testid="markdown-view-toggle" class="shrink-0">
        <SegmentedControl
          size="sm"
          items={MARKDOWN_VIEW_ITEMS}
          value={markdownView}
          aria-label={isHtml ? 'HTML view' : 'Markdown view'}
          onValueChange={(value) => onSelectMarkdownView(value as MarkdownView)}
        />
      </span>
    {/if}
    <DropdownMenu.Root bind:open={moreMenuOpen}>
      <DropdownMenu.Trigger
        class={buttonVariants({ variant: 'ghost', size: 'icon-sm' })}
        aria-label="More editor actions"
      >
        <Ellipsis class="size-[14px]" aria-hidden="true" />
      </DropdownMenu.Trigger>
      <DropdownMenu.Content class="w-auto min-w-[200px] animate-none!" align="end" onEscapeKeydown={closeAllMenus}>
        <DropdownMenu.Item
          disabled={!dirty || hasConflict || readOnly}
          onSelect={onSaveActiveFile}
        >
          <Save class="size-3.5" aria-hidden="true" />
          Save active file
        </DropdownMenu.Item>
        <DropdownMenu.Item onSelect={onCloseAllOpenEditors}>
          <X class="size-3.5" aria-hidden="true" />
          Close all open editors
        </DropdownMenu.Item>
      </DropdownMenu.Content>
    </DropdownMenu.Root>
  </div>
</div>

<style>
  .editor-header {
    display: flex;
    align-items: center;
    justify-content: flex-end;
    gap: 8px;
    flex: 0 0 auto;
    box-sizing: border-box;
    width: 100%;
    min-width: 0;
    height: 44px;
    overflow: hidden;
    background: var(--color-surface);
    padding: 0 8px 0 10px;
  }

  .editor-breadcrumb-row {
    flex: 1 1 auto;
    min-width: 0;
    overflow: hidden;
  }

  .editor-breadcrumb-row :global(.breadcrumb-trigger) {
    min-height: 24px;
    min-width: 0;
    max-width: 240px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    border-radius: 9999px;
    padding: 0 6px;
    color: var(--color-text-2);
    font-size: 13px;
  }

  .editor-breadcrumb-row :global(li:last-child .breadcrumb-trigger) {
    color: var(--color-text);
    font-weight: 500;
  }

  .editor-breadcrumb-row :global(.breadcrumb-trigger:hover),
  .editor-breadcrumb-row :global(.breadcrumb-trigger[data-state='open']) {
    background: var(--color-elevated);
    color: var(--color-text);
  }

  .editor-breadcrumb-row :global(.breadcrumb-trigger:focus-visible) {
    outline: 2px solid var(--color-focus);
    outline-offset: -2px;
  }

  .editor-controls {
    display: flex;
    align-items: center;
    gap: 8px;
    flex: 0 0 auto;
    min-width: max-content;
  }
</style>
