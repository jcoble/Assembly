<script lang="ts">
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import Eye from '@lucide/svelte/icons/eye';
  import EyeOff from '@lucide/svelte/icons/eye-off';
  import { tick, type Snippet } from 'svelte';
  import type { DiffMode, GitDiffRecord } from '@/entities/git-repository';
  import { Button } from '@/shared/ui/button';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { FileIcon } from '@/shared/ui/file-icon';
  import { IconButton } from '@/shared/ui/icon-button';
  import {
    changedFileTree,
    parsedDiffOf,
    splitRows,
    unifiedRows,
    type DiffRow,
    type SplitRow
  } from '../model/diffRows';
  import MultiFileDiffBody from './MultiFileDiffBody.svelte';
  import MultiFileDiffTree from './MultiFileDiffTree.svelte';

  interface Props {
    files: readonly GitDiffRecord[];
    mode: DiffMode;
    focusPath?: string;
    onOpenLine?: (relativePath: string, line: number | null) => void;
    onLoadFullText?: (relativePath: string) => void;
    viewed?: Record<string, true>;
    onLineComment?: (relativePath: string, side: 'LEFT' | 'RIGHT', line: number) => void;
    fileFooter?: Snippet<[string]>;
  }
  let {
    files,
    mode,
    focusPath = '',
    onOpenLine,
    onLoadFullText,
    viewed = $bindable({}),
    onLineComment,
    fileFooter
  }: Props = $props();

  const MAX_ROWS = 2000;
  const LINE_PX = 20;
  const BAR_PX = 28;

  let filter = $state('');
  let activePath = $state('');
  let closedFolders = $state<Record<string, true>>({});
  let mounted = $state<Record<string, true>>({});
  let expanded = $state<Record<string, string[]>>({});
  let textRequested = $state<Record<string, true>>({});
  let openMenuPath = $state<string | null>(null);
  const sections: Record<string, HTMLElement> = {};
  let scroller = $state<HTMLElement | null>(null);

  const byPath = $derived(new Map(files.map((file) => [file.relativePath, file])));
  const shownPaths = $derived.by(() => {
    const needle = filter.trim().toLowerCase();
    return files
      .map((file) => file.relativePath)
      .filter((path) => !needle || path.toLowerCase().includes(needle));
  });
  const tree = $derived(changedFileTree(shownPaths));
  const ordered = $derived(
    tree.filter((entry) => entry.kind === 'file').map((entry) => byPath.get(entry.path)!)
  );
  const visibleTree = $derived(
    tree.filter(
      (entry) => !Object.keys(closedFolders).some((folder) => entry.path.startsWith(`${folder}/`))
    )
  );

  function fullLines(file: GitDiffRecord): string[] | null {
    if (file.modifiedContent === null || file.modifiedContent === undefined) return null;
    const lines = file.modifiedContent.replace(/\r\n/g, '\n').split('\n');
    if (lines.at(-1) === '') lines.pop();
    return lines;
  }

  function rowsOf(file: GitDiffRecord): DiffRow[] {
    const canLoad = Boolean(onLoadFullText) && !textRequested[file.relativePath];
    return unifiedRows(
      parsedDiffOf(file),
      fullLines(file),
      new Set(expanded[file.relativePath] ?? []),
      canLoad
    ).slice(0, MAX_ROWS);
  }

  function heightOf(rows: readonly (DiffRow | SplitRow)[]): number {
    return rows.reduce(
      (total, row) => total + (row.kind === 'gap' ? BAR_PX : row.kind === 'label' ? 24 : LINE_PX),
      0
    );
  }

  function openGap(file: GitDiffRecord, key: string): void {
    const path = file.relativePath;
    expanded[path] = [...(expanded[path] ?? []), key];
    if (fullLines(file) === null && onLoadFullText && !textRequested[path]) {
      textRequested[path] = true;
      onLoadFullText(path);
    }
  }

  export function reset(): void {
    expanded = {};
    textRequested = {};
  }

  let jumpSeq = 0;

  async function jumpTo(path: string): Promise<void> {
    const seq = ++jumpSeq;
    activePath = path;
    if (!mounted[path]) mounted[path] = true;
    sections[path]?.scrollIntoView({ block: 'start' });
    await tick();
    if (seq !== jumpSeq) return;
    sections[path]?.scrollIntoView({ block: 'start' });
  }

  let jumpedTo = '';
  $effect(() => {
    const path = focusPath;
    if (!path || path === jumpedTo || !byPath.has(path) || !sections[path]) return;
    jumpedTo = path;
    void jumpTo(path);
  });

  let observer: IntersectionObserver | null = null;
  $effect(() => {
    if (!scroller) return;
    const watcher = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          const path = (entry.target as HTMLElement).dataset.path;
          if (entry.isIntersecting && path && !mounted[path]) mounted[path] = true;
        }
      },
      { root: scroller, rootMargin: '100% 0px' }
    );
    observer = watcher;
    for (const element of Object.values(sections)) watcher.observe(element);
    return () => {
      watcher.disconnect();
      observer = null;
    };
  });

  function watch(element: HTMLElement, path: string) {
    sections[path] = element;
    observer?.observe(element);
    return {
      update(nextPath: string) {
        if (nextPath !== path) {
          delete sections[path];
          path = nextPath;
          sections[path] = element;
        }
      },
      destroy() {
        observer?.unobserve(element);
        if (sections[path] === element) delete sections[path];
      }
    };
  }

  function folderOf(path: string): string {
    const slash = path.lastIndexOf('/');
    return slash < 0 ? '' : path.slice(0, slash + 1);
  }

  function nameOf(path: string): string {
    return path.slice(path.lastIndexOf('/') + 1);
  }

  function toggleViewed(path: string): void {
    if (viewed[path]) delete viewed[path];
    else viewed[path] = true;
  }

  function toggleFolder(path: string): void {
    if (closedFolders[path]) delete closedFolders[path];
    else closedFolders[path] = true;
  }

  async function copyPath(path: string): Promise<void> {
    if (typeof navigator === 'undefined' || !navigator.clipboard) return;
    try {
      await navigator.clipboard.writeText(path);
    } catch {
      // Clipboard permission denied or unavailable.
    }
  }
</script>

{#if openMenuPath !== null}
  <DropdownMenu.Portal>
    <div
      class="dismiss-backdrop z-[249]"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        openMenuPath = null;
      }}
    ></div>
  </DropdownMenu.Portal>
{/if}

<div class="multi-diff" data-selectable="true">
  <div class="files" bind:this={scroller}>
    {#each ordered as file (file.relativePath)}
      {@const parsed = parsedDiffOf(file)}
      {@const rows = rowsOf(file)}
      {@const pairs = mode === 'side-by-side' ? splitRows(rows) : null}
      <section
        class="file"
        data-path={file.relativePath}
        use:watch={file.relativePath}
      >
        <header class="file-head">
          <FileIcon fileName={nameOf(file.relativePath)} />
          <span class="file-path" title={file.relativePath}>
            <span class="dir">{folderOf(file.relativePath)}</span>{nameOf(file.relativePath)}
          </span>
          <span class="counts"><em>+{parsed.addedCount}</em> <del>-{parsed.removedCount}</del></span>
          <IconButton
            label={viewed[file.relativePath] ? 'Mark as not viewed' : 'Mark as viewed'}
            size="xs"
            onclick={() => toggleViewed(file.relativePath)}
          >
            {#if viewed[file.relativePath]}<EyeOff size={14} />{:else}<Eye size={14} />{/if}
          </IconButton>
          <DropdownMenu.Root
            open={openMenuPath === file.relativePath}
            onOpenChange={(next) => {
              openMenuPath = next
                ? file.relativePath
                : openMenuPath === file.relativePath
                  ? null
                  : openMenuPath;
            }}
          >
            <DropdownMenu.Trigger>
              {#snippet child({ props })}
                <Button
                  {...props}
                  variant="ghost"
                  size="icon-xs"
                  class="min-h-7 min-w-7"
                  aria-label="More file actions"
                  title="More file actions"
                >
                  <Ellipsis size={14} />
                </Button>
              {/snippet}
            </DropdownMenu.Trigger>
            <DropdownMenu.Content align="end">
              {#if onOpenLine}
                <DropdownMenu.Item onSelect={() => onOpenLine?.(file.relativePath, null)}>
                  Open in editor
                </DropdownMenu.Item>
              {/if}
              <DropdownMenu.Item onSelect={() => void copyPath(file.relativePath)}>
                Copy path
              </DropdownMenu.Item>
            </DropdownMenu.Content>
          </DropdownMenu.Root>
        </header>
        {#if viewed[file.relativePath]}
          <!-- Viewed: lines fold away until unmarked. -->
        {:else if file.isBinary || parsed.isBinary}
          <p class="notice">Binary file, so there is no line-by-line comparison.</p>
        {:else if parsed.isEmpty}
          <p class="notice">No line changes to show.</p>
        {:else if !mounted[file.relativePath]}
          <div style:height={`${heightOf(pairs ?? rows) + 12}px`}></div>
        {:else}
          <MultiFileDiffBody
            {file}
            {rows}
            {pairs}
            {onOpenLine}
            {onLineComment}
            onOpenGap={openGap}
          />
        {/if}
        {#if rows.length === MAX_ROWS && !parsed.isEmpty && !viewed[file.relativePath]}
          <p class="notice">Showing the first {MAX_ROWS} lines of this file's changes.</p>
        {/if}
        {@render fileFooter?.(file.relativePath)}
      </section>
    {:else}
      <p class="notice">{filter ? 'No changed file matches the filter.' : 'No changes.'}</p>
    {/each}
  </div>

  <MultiFileDiffTree
    bind:filter
    {visibleTree}
    {byPath}
    {closedFolders}
    {activePath}
    {viewed}
    onToggleFolder={toggleFolder}
    onJumpTo={(path) => void jumpTo(path)}
  />
</div>

<style>
  .multi-diff { display: flex; flex: 1 1 auto; min-height: 0; min-width: 0; background: var(--color-bg); color: var(--color-text-2); font-size: 13px; }
  .files { flex: 1 1 auto; min-width: 0; overflow-y: auto; padding-bottom: 24px; }
  .file { border-bottom: 1px solid var(--color-border); }
  .file-head { position: sticky; top: 0; z-index: 2; display: flex; align-items: center; gap: 8px; min-height: 36px; padding: 4px 8px 4px 12px; background: var(--color-bg); border-bottom: 1px solid var(--color-border); }
  .file-path { flex: 1 1 auto; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; color: var(--color-text); }
  .dir { color: var(--color-text-3); }
  .counts { flex: 0 0 auto; font: 12px var(--font-mono); }
  .counts em { color: var(--color-good); font-style: normal; }
  .counts del { color: var(--color-bad); text-decoration: none; }
  .notice { margin: 0; padding: 10px 12px; color: var(--color-text-3); font-size: 13px; }
</style>
