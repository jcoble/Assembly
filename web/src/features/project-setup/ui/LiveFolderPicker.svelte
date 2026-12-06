<!--
  LiveFolderPicker.svelte — embedded live-filtering folder browser swapped inside the 540px
  ProjectSetupDialog (both from setup tabs and standalone `pickFolder` mode).
  Separates pasteable Path bar + `Up ..` from auto-focused Live Filter input with full keyboard nav.
-->
<script lang="ts">
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import CircleAlert from '@lucide/svelte/icons/circle-alert';
  import Cloud from '@lucide/svelte/icons/cloud';
  import Folder from '@lucide/svelte/icons/folder';
  import Laptop from '@lucide/svelte/icons/laptop';
  import Search from '@lucide/svelte/icons/search';
  import X from '@lucide/svelte/icons/x';
  import { onDestroy, tick, untrack } from 'svelte';

  import { projectDirectoryStore } from '@/entities/project';
  import { isSocketAbort } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import {
    listSetupFolders,
    pickNativeOsFolder,
    type SetupFolderListing
  } from '../api/projectSetupSocket';
  import {
    filterAndSortFolders,
    folderBaseName,
    normalizeFolderListingEntries,
    normalizeFolderPath,
    parentFolderPath
  } from '../model/folderFilter';

  interface Props {
    machine: string;
    machineLabel: string;
    initialPath: string;
    title?: string;
    confirmLabel?: string;
    showBack?: boolean;
    confirming?: boolean;
    externalError?: string;
    onHomeResolved?: (machine: string, homePath: string) => void;
    onBack?: () => void;
    onCancel: () => void;
    onConfirm: (path: string) => void | Promise<void>;
  }

  let {
    machine,
    machineLabel,
    initialPath,
    title = 'Choose folder',
    confirmLabel = '',
    showBack = true,
    confirming = false,
    externalError = '',
    onHomeResolved,
    onBack,
    onCancel,
    onConfirm
  }: Props = $props();

  const isMac =
    typeof navigator !== 'undefined' && /Mac/i.test(navigator.platform || navigator.userAgent);
  const nativePickerLabel = isMac ? 'Open in Finder' : 'Browse OS…';
  const modKeyGlyph = isMac ? '⌘' : 'Ctrl+';

  const listScope = createAbortScope();
  const osPickerScope = createAbortScope();

  let currentPath = $state('');
  let pathInput = $state('');
  let filter = $state('');
  let includeHidden = $state(false);
  let listing = $state<SetupFolderListing | null>(null);
  let loading = $state(false);
  let listError = $state('');
  let selectedIndex = $state(-1);
  let homePath = $state('');
  let directoryWasTruncated = $state(false);
  let activeServerFilter = $state<string | null>(null);

  let filterInputEl = $state<HTMLInputElement | null>(null);
  let listScrollEl = $state<HTMLDivElement | null>(null);
  let rowElements = $state<(HTMLDivElement | null)[]>([]);

  const entries = $derived(
    normalizeFolderListingEntries(listing, projectDirectoryStore.list, machine)
  );
  const filteredEntries = $derived(filterAndSortFolders(entries, filter, includeHidden));
  const highlightedEntry = $derived(
    selectedIndex >= 0 && selectedIndex < filteredEntries.length
      ? filteredEntries[selectedIndex]
      : null
  );
  const normalizedPathInput = $derived(normalizeFolderPath(pathInput, homePath));
  const targetPath = $derived(highlightedEntry?.path || normalizedPathInput || currentPath);
  const targetName = $derived(folderBaseName(targetPath) || targetPath);
  const resolvedConfirmLabel = $derived(
    confirmLabel.trim() || (targetName ? `Select “${targetName}”` : 'Select folder')
  );
  const activeError = $derived(externalError || listError);
  const totalCount = $derived(listing?.totalMatched ?? entries.length);
  const countSummary = $derived.by(() => {
    const q = filter.trim();
    if (q) {
      return `${filteredEntries.length} of ${totalCount} ${totalCount === 1 ? 'folder' : 'folders'} matching “${q}”`;
    }
    const shown = filteredEntries.length;
    if (listing?.truncated) return `Showing ${shown}+ folders`;
    return `${shown} ${shown === 1 ? 'folder' : 'folders'}`;
  });

  export async function focusFilter(): Promise<void> {
    await tick();
    filterInputEl?.focus();
  }

  function withTrailingSlash(path: string): string {
    if (!path) return '';
    return path.endsWith('/') ? path : `${path}/`;
  }

  async function scrollHighlightedIntoView(index: number): Promise<void> {
    if (index < 0) return;
    await tick();
    rowElements[index]?.scrollIntoView({ block: 'nearest' });
  }

  async function loadDirectory(
    rawPath: string,
    opts: { clearFilter?: boolean; serverFilter?: string | null; hidden?: boolean } | undefined = undefined
  ): Promise<void> {
    const requested = rawPath.trim() || '~';
    const clearFilter = opts?.clearFilter ?? true;
    const nextHidden = opts?.hidden ?? includeHidden;
    const serverFilter = opts?.serverFilter ?? null;

    const signal = listScope.next();
    loading = true;
    listError = '';
    if (!pathInput && requested !== '~') {
      pathInput = withTrailingSlash(normalizeFolderPath(requested, homePath));
    }
    try {
      const result = await listSetupFolders(
        {
          machine,
          path: requested,
          filter: serverFilter,
          includeHidden: nextHidden
        },
        signal
      );
      if (signal.aborted) return;
      listing = result;
      const normalized = normalizeFolderPath(result.path);
      if (normalized !== currentPath) {
        directoryWasTruncated = false;
        activeServerFilter = null;
      }
      if (result.truncated) directoryWasTruncated = true;
      activeServerFilter = serverFilter;
      currentPath = normalized;
      pathInput = withTrailingSlash(normalized);
      if (requested === '~' && normalized) {
        homePath = normalized;
        onHomeResolved?.(machine, normalized);
      }
      if (clearFilter) {
        filter = '';
        selectedIndex = -1;
      } else {
        selectedIndex = filter.trim() ? 0 : -1;
      }
      if (listScrollEl) listScrollEl.scrollTop = 0;
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      listError = presentError(error).summary;
    } finally {
      if (!signal.aborted) loading = false;
    }
  }

  function drillInto(folderPath: string): void {
    void loadDirectory(folderPath, { clearFilter: true });
    void focusFilter();
  }

  function goUp(): void {
    const base = currentPath || normalizedPathInput;
    const parent = parentFolderPath(base);
    if (!parent || parent === base) return;
    void loadDirectory(parent, { clearFilter: true });
    void focusFilter();
  }

  function handleFilterInput(): void {
    const trimmed = filter.trim();
    selectedIndex = trimmed.length > 0 ? 0 : -1;
    if (
      directoryWasTruncated ||
      activeServerFilter !== null ||
      (trimmed.startsWith('.') && !includeHidden)
    ) {
      void loadDirectory(currentPath || '~', {
        clearFilter: false,
        serverFilter: trimmed || null,
        hidden: includeHidden || trimmed.startsWith('.')
      });
    }
  }

  function toggleHidden(): void {
    includeHidden = !includeHidden;
    const trimmed = filter.trim();
    void loadDirectory(currentPath || '~', {
      clearFilter: false,
      serverFilter: trimmed || null,
      hidden: includeHidden || trimmed.startsWith('.')
    });
  }

  function handlePathKeydown(event: KeyboardEvent): void {
    if (event.key === 'Enter' && (event.metaKey || event.ctrlKey)) {
      event.preventDefault();
      event.stopPropagation();
      confirmSelection();
      return;
    }
    if (event.key === 'Enter') {
      event.preventDefault();
      event.stopPropagation();
      const target = normalizeFolderPath(pathInput, homePath) || '~';
      void loadDirectory(target, { clearFilter: true });
      void focusFilter();
      return;
    }
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      event.stopPropagation();
      if (filteredEntries.length > 0) {
        selectedIndex = 0;
        void scrollHighlightedIntoView(0);
      }
      filterInputEl?.focus();
    }
  }

  function handleFilterKeydown(event: KeyboardEvent): void {
    if (event.key === 'Enter' && (event.metaKey || event.ctrlKey)) {
      event.preventDefault();
      event.stopPropagation();
      confirmSelection();
      return;
    }
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      if (filteredEntries.length === 0) return;
      const next = selectedIndex < filteredEntries.length - 1 ? selectedIndex + 1 : 0;
      selectedIndex = next;
      void scrollHighlightedIntoView(next);
      return;
    }
    if (event.key === 'ArrowUp') {
      event.preventDefault();
      if (filteredEntries.length === 0) return;
      if (selectedIndex > 0) {
        selectedIndex = selectedIndex - 1;
        void scrollHighlightedIntoView(selectedIndex);
      } else if (selectedIndex === 0 && !filter.trim()) {
        selectedIndex = -1;
      } else {
        selectedIndex = filteredEntries.length - 1;
        void scrollHighlightedIntoView(selectedIndex);
      }
      return;
    }
    if (event.key === 'Enter') {
      event.preventDefault();
      event.stopPropagation();
      if (highlightedEntry) {
        drillInto(highlightedEntry.path);
      }
      return;
    }
    if (event.key === 'Backspace' && filter.length === 0) {
      event.preventDefault();
      goUp();
    }
  }

  function confirmSelection(): void {
    if (confirming || !targetPath) return;
    void onConfirm(normalizeFolderPath(targetPath, homePath));
  }

  async function openNativePicker(): Promise<void> {
    const signal = osPickerScope.next();
    listError = '';
    try {
      const picked = await pickNativeOsFolder(targetPath || currentPath || null, signal);
      if (signal.aborted) return;
      if (picked.path) {
        await loadDirectory(picked.path, { clearFilter: true });
        await focusFilter();
      }
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      listError = presentError(error).summary;
    }
  }

  // Clamp selectedIndex if filtered results shrink.
  $effect(() => {
    const len = filteredEntries.length;
    if (len === 0 && selectedIndex !== -1) {
      selectedIndex = -1;
    } else if (selectedIndex >= len) {
      selectedIndex = len - 1;
    }
  });

  // Initial directory load & auto-focus Live Filter input on mount or machine switch.
  // Never track `initialPath` (home resolution updates parent state) and never dispose scopes here.
  $effect(() => {
    const startMachine = machine;
    void startMachine;
    return untrack(() => {
      directoryWasTruncated = false;
      activeServerFilter = null;
      void loadDirectory(initialPath.trim() || '~', { clearFilter: true });
      void focusFilter();
      return () => {
        listScope.next();
        osPickerScope.next();
      };
    });
  });

  onDestroy(() => {
    listScope.dispose();
    osPickerScope.dispose();
  });
</script>

<div class="picker-shell" data-testid="live-folder-picker">
  <div class="picker-top">
    <div class="picker-top-left">
      {#if showBack && onBack}
        <Button type="button" variant="secondary" size="sm" onclick={onBack}>
          <ArrowLeft size={13} />
          <span>Back to setup</span>
        </Button>
      {/if}
      <span class="picker-title">{title}</span>
      <span class="machine-pill">
        {#if machine === 'local'}
          <Laptop size={12} />
        {:else}
          <Cloud size={12} />
        {/if}
        <span>{machineLabel}</span>
      </span>
    </div>

    {#if machine === 'local'}
      <Button
        type="button"
        variant="secondary"
        size="sm"
        disabled={confirming}
        onclick={() => void openNativePicker()}
      >
        {nativePickerLabel}
      </Button>
    {/if}
  </div>

  <div class="path-row">
    <span class="path-label">Path</span>
    <Input
      aria-label="Folder path"
      data-testid="folder-picker-path"
      class="h-8 flex-1 font-mono text-[12px]"
      bind:value={pathInput}
      onkeydown={handlePathKeydown}
      disabled={confirming}
      autocomplete="off"
    />
    <Button
      type="button"
      variant="secondary"
      size="sm"
      disabled={confirming || currentPath === '/'}
      onclick={goUp}
      data-testid="folder-picker-up"
    >
      Up ..
    </Button>
  </div>

  <div class="filter-box">
    <Search size={14} class="shrink-0 text-muted-foreground" />
    <input
      bind:this={filterInputEl}
      type="text"
      class="filter-input"
      placeholder="Filter folders…"
      aria-label="Filter folders"
      data-testid="folder-picker-filter"
      bind:value={filter}
      oninput={handleFilterInput}
      onkeydown={handleFilterKeydown}
      disabled={confirming}
      autocomplete="off"
    />
    <button
      type="button"
      class="hidden-toggle"
      class:active={includeHidden}
      title={includeHidden ? 'Hide dotfiles' : 'Show hidden folders'}
      aria-label="Show hidden folders"
      aria-pressed={includeHidden}
      onclick={toggleHidden}
    >
      .*
    </button>
    {#if filter}
      <button
        type="button"
        class="filter-clear"
        aria-label="Clear filter"
        onclick={() => {
          filter = '';
          handleFilterInput();
          filterInputEl?.focus();
        }}
      >
        <X size={13} />
      </button>
    {/if}
  </div>

  {#if activeError}
    <div class="picker-error" role="alert" data-testid="folder-picker-error">
      <CircleAlert size={14} class="shrink-0" />
      <span>{activeError}</span>
    </div>
  {/if}

  <div
    class="folder-list"
    role="listbox"
    aria-label={`Folders on ${machineLabel}`}
    bind:this={listScrollEl}
  >
    {#if loading && !listing}
      <div class="list-empty">Loading folders…</div>
    {:else if filteredEntries.length === 0}
      <div class="list-empty">
        {filter.trim() ? `No folders matching “${filter.trim()}”.` : 'No subfolders here.'}
      </div>
    {:else}
      {#each filteredEntries as entry, index (entry.path)}
        {@const active = index === selectedIndex}
        <div
          bind:this={rowElements[index]}
          role="option"
          aria-selected={active}
          tabindex="-1"
          class="folder-row"
          class:active
          data-testid="folder-picker-row"
          onclick={() => (selectedIndex = index)}
          ondblclick={() => drillInto(entry.path)}
          onkeydown={(event) => {
            if (event.key === 'Enter') {
              event.preventDefault();
              drillInto(entry.path);
            }
          }}
        >
          <Folder size={14} class="folder-icon shrink-0" />
          <span class="folder-name" title={entry.name}>
            {#each entry.matchSpans as span, spanIdx (spanIdx)}
              {#if span.matched}
                <span class="match-hl">{span.text}</span>
              {:else}
                {span.text}
              {/if}
            {/each}
          </span>

          <div class="row-chips">
            {#if entry.alreadyAddedProjectId}
              <span class="in-projects-tag">In Projects</span>
            {/if}
            {#if entry.isGit}
              <span class="git-chip">
                {entry.branch ? `Git · ${entry.branch}` : 'Git'}
              </span>
            {:else}
              <span class="folder-chip">Folder</span>
            {/if}
            <button
              type="button"
              class="drill-btn"
              title={`Open ${entry.name}`}
              aria-label={`Open ${entry.name}`}
              onclick={(event) => {
                event.stopPropagation();
                drillInto(entry.path);
              }}
            >
              <ChevronRight size={13} />
            </button>
          </div>
        </div>
      {/each}
    {/if}
  </div>

  <div class="picker-hints">
    <span class="hint-keys">
      <kbd>↑↓</kbd> Move · <kbd>↵</kbd> Open · <kbd>⌫</kbd> Up · <kbd>{modKeyGlyph}↵</kbd> Select
    </span>
    <span class="hint-count" title={countSummary}>{countSummary}</span>
  </div>

  <div class="picker-footer">
    <span class="target-path" title={targetPath}>{targetPath || 'No folder selected'}</span>
    <div class="footer-actions">
      <Button type="button" variant="ghost" size="sm" onclick={onCancel}>Cancel</Button>
      <Button
        type="button"
        size="sm"
        disabled={confirming || !targetPath}
        data-testid="folder-picker-confirm"
        onclick={confirmSelection}
      >
        {confirming ? 'Applying…' : resolvedConfirmLabel}
      </Button>
    </div>
  </div>
</div>

<style>
  .picker-shell { display: flex; flex-direction: column; gap: 10px; min-width: 0; }
  .picker-top { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
  .picker-top-left { display: flex; align-items: center; gap: 8px; min-width: 0; }
  .picker-title { font-size: 14px; font-weight: 600; color: var(--color-text); white-space: nowrap; }
  .machine-pill { display: inline-flex; align-items: center; gap: 5px; height: 22px; padding: 0 8px; border-radius: 6px; background: var(--color-elevated); border: 1px solid var(--color-border); color: var(--color-text-2); font-size: 11.5px; }
  .path-row { display: flex; align-items: center; gap: 8px; }
  .path-label { font-size: 12px; color: var(--color-text-3); flex-shrink: 0; }
  .filter-box { display: flex; align-items: center; gap: 8px; height: 34px; padding: 0 10px; border-radius: var(--radius-sm); background: var(--color-surface); border: 1px solid var(--color-field-border); }
  .filter-box:focus-within { border-color: var(--color-accent); }
  .filter-input { flex: 1; min-width: 0; border: none; background: transparent; color: var(--color-text); font-size: 13px; outline: none; }
  .filter-input::placeholder { color: var(--color-text-3); }
  .hidden-toggle { border: 1px solid transparent; border-radius: 4px; background: transparent; color: var(--color-text-3); font-family: var(--font-mono); font-size: 11px; padding: 1px 5px; cursor: pointer; }
  .hidden-toggle:hover { background: var(--color-hover); color: var(--color-text); }
  .hidden-toggle.active { background: var(--color-good-bg); border-color: color-mix(in srgb, var(--color-accent) 40%, transparent); color: var(--color-accent); }
  .filter-clear { display: inline-flex; align-items: center; justify-content: center; width: 20px; height: 20px; border: none; border-radius: 4px; background: transparent; color: var(--color-text-3); cursor: pointer; }
  .filter-clear:hover { background: var(--color-hover); color: var(--color-text); }
  .picker-error { display: flex; align-items: center; gap: 8px; padding: 8px 10px; border-radius: var(--radius-sm); background: var(--color-bad-bg); border: 1px solid color-mix(in srgb, var(--color-bad) 36%, transparent); color: var(--color-bad); font-size: 12px; }
  .folder-list { display: flex; flex-direction: column; gap: 2px; height: 248px; overflow-y: auto; padding: 4px; border-radius: var(--radius-md); background: rgba(0, 0, 0, 0.16); border: 1px solid var(--color-border); }
  .list-empty { margin: auto; padding: 24px 12px; color: var(--color-text-3); font-size: 12.5px; text-align: center; }
  .folder-row { display: flex; align-items: center; gap: 8px; padding: 7px 8px; border-radius: var(--radius-sm); border: 1px solid transparent; cursor: pointer; user-select: none; }
  .folder-row:hover { background: var(--color-hover); }
  .folder-row.active { background: var(--color-good-bg); border-color: color-mix(in srgb, var(--color-accent) 42%, transparent); }
  .folder-row :global(.folder-icon) { color: var(--color-text-2); }
  .folder-row.active :global(.folder-icon) { color: var(--color-accent); }
  .folder-name { min-width: 0; flex: 1; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: 13px; color: var(--color-text); }
  .match-hl { color: var(--color-accent); font-weight: 600; }
  .row-chips { display: flex; align-items: center; gap: 6px; flex-shrink: 0; }
  .in-projects-tag { font-size: 11px; color: var(--color-text-3); }
  .git-chip { padding: 1px 7px; border-radius: 999px; background: var(--color-good-bg); color: var(--color-accent); font-size: 11px; font-weight: 600; }
  .folder-chip { padding: 1px 7px; border-radius: 999px; background: rgba(255, 255, 255, 0.06); color: var(--color-text-3); font-size: 11px; font-weight: 500; }
  .drill-btn { display: inline-flex; align-items: center; justify-content: center; width: 20px; height: 20px; border: none; border-radius: 4px; background: transparent; color: var(--color-text-3); cursor: pointer; }
  .drill-btn:hover { background: var(--color-selected); color: var(--color-text); }
  .picker-hints { display: flex; align-items: center; justify-content: space-between; gap: 8px; min-width: 0; font-size: 11px; color: var(--color-text-3); }
  .hint-keys { white-space: nowrap; flex-shrink: 0; }
  .hint-keys kbd { padding: 1px 4px; border-radius: 4px; background: var(--color-elevated); border: 1px solid var(--color-border); color: var(--color-text-2); font-family: inherit; font-size: 10.5px; }
  .hint-count { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-variant-numeric: tabular-nums; text-align: right; }
  .picker-footer { display: flex; align-items: center; justify-content: space-between; gap: 10px; padding-top: 8px; border-top: 1px solid var(--color-border); }
  .target-path { min-width: 0; flex: 1; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-family: var(--font-mono); font-size: 11.5px; color: var(--color-text-2); }
  .footer-actions { display: flex; align-items: center; gap: 6px; flex-shrink: 0; }
</style>
