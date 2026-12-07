<script lang="ts">
  /**
   * Collapsible Staged / Changes / Untracked sections rendered inside `SourceControlPanel`.
   */
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import type { GitWorkingFile } from '@/entities/git-repository';
  import { Chip } from '@/shared/ui/chip';
  import type { SourceControlSection } from '../model/sourceControlSections';
  import ChangedFileRow from './ChangedFileRow.svelte';

  interface Props {
    sections: SourceControlSection[];
    totalFiles: number;
    root: string;
    selectedPath: string;
    canWrite: boolean;
    canOpenInEditor: boolean;
    readOnlyReason: string;
    busy: boolean;
    isRemote: boolean;
    targetKey: string;
    onStage: (file: GitWorkingFile) => void;
    onUnstage: (file: GitWorkingFile) => void;
    onRequestDiscard: (file: GitWorkingFile) => void;
    onActionError: (message: string) => void;
  }

  let {
    sections,
    totalFiles,
    root,
    selectedPath,
    canWrite,
    canOpenInEditor,
    readOnlyReason,
    busy,
    isRemote,
    targetKey,
    onStage,
    onUnstage,
    onRequestDiscard,
    onActionError
  }: Props = $props();

  let sectionOverrides = $state<Record<string, boolean>>({});
  let lastTargetKey = '';
  $effect(() => {
    if (targetKey === lastTargetKey) return;
    lastTargetKey = targetKey;
    sectionOverrides = {};
  });

  function isSectionOpen(id: string, fileCount: number): boolean {
    if (id in sectionOverrides) return Boolean(sectionOverrides[id]);
    return fileCount > 0 && totalFiles <= 200;
  }

  function toggleSection(id: string, fileCount: number): void {
    sectionOverrides = { ...sectionOverrides, [id]: !isSectionOpen(id, fileCount) };
  }
</script>

{#each sections as section (section.id)}
  {@const open = isSectionOpen(section.id, section.files.length)}
  <section class="flex min-w-0 flex-col">
    <button
      type="button"
      class="flex min-h-6 items-center gap-1 rounded-md px-2 text-left text-sm
             font-medium tracking-wide text-muted-foreground uppercase outline-none
             transition-colors hover:text-foreground focus-visible:ring-3
             focus-visible:ring-ring/50"
      aria-expanded={open}
      data-testid={`source-control-section-${section.id}`}
      onclick={() => toggleSection(section.id, section.files.length)}
    >
      <ChevronRight class={`chevron size-3.5 ${open ? 'is-open' : ''}`} aria-hidden="true" />
      <span>{section.label}</span>
      <Chip tone="count">{section.files.length}</Chip>
    </button>

    {#if open}
      {#if section.files.length === 0}
        <p class="px-2 py-1 text-sm text-muted-foreground">
          {section.id === 'staged'
            ? 'Nothing is staged yet.'
            : section.id === 'untracked'
              ? 'No new files.'
              : 'No changes to files git already knows about.'}
        </p>
      {:else}
        {#each section.files as file (section.id + ':' + file.relativePath)}
          <ChangedFileRow
            {file}
            {root}
            selected={selectedPath === file.relativePath}
            {canWrite}
            {canOpenInEditor}
            {readOnlyReason}
            {busy}
            {isRemote}
            {onStage}
            {onUnstage}
            {onRequestDiscard}
            {onActionError}
          />
        {/each}
      {/if}
    {/if}
  </section>
{/each}

<style>
  section :global(.row) {
    content-visibility: auto;
    contain-intrinsic-size: auto 28px;
  }

  section :global(.chevron) {
    transition: transform 120ms ease-out;
  }
  section :global(.chevron.is-open) {
    transform: rotate(90deg);
  }
  @media (prefers-reduced-motion: reduce) {
    section :global(.chevron) {
      transition: none;
    }
  }
</style>
