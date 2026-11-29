<script lang="ts">
  import ChevronLeft from '@lucide/svelte/icons/chevron-left';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import Link from '@lucide/svelte/icons/link';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import type { DiffMode } from '@/entities/git-repository';
  import { buttonVariants } from '@/shared/ui/button';
  import { IconButton } from '@/shared/ui/icon-button';
  import { SegmentedControl } from '@/shared/ui/segmented-control';

  const DIFF_MODES = [
    { value: 'unified', label: 'Unified' },
    { value: 'side-by-side', label: 'Side by side' }
  ];

  interface Props {
    url: string;
    page: 'summary' | 'changes';
    diffMode: DiffMode;
    changeTotals: { additions: number; deletions: number } | null;
    linkCopied: boolean;
    refreshDisabled: boolean;
    onBack: () => void;
    onCopyLink: () => void;
    onRefresh: () => void;
  }

  let {
    url,
    page = $bindable<'summary' | 'changes'>('summary'),
    diffMode = $bindable<DiffMode>('unified'),
    changeTotals,
    linkCopied,
    refreshDisabled,
    onBack,
    onCopyLink,
    onRefresh
  }: Props = $props();
</script>

<div class="page-bar">
  <IconButton label="All pull requests" onclick={onBack}><ChevronLeft /></IconButton>
  <div class="switch" role="group" aria-label="Pull request view">
    <button
      type="button"
      class:active={page === 'summary'}
      aria-pressed={page === 'summary'}
      onclick={() => (page = 'summary')}
    >
      Summary
    </button>
    <button
      type="button"
      class:active={page === 'changes'}
      aria-pressed={page === 'changes'}
      onclick={() => (page = 'changes')}
    >
      Changes
      {#if changeTotals}
        <span class="add">+{changeTotals.additions}</span>
        <span class="del">−{changeTotals.deletions}</span>
      {/if}
    </button>
  </div>
  <span class="spacer"></span>
  {#if page === 'changes'}
    <SegmentedControl
      size="sm"
      items={DIFF_MODES}
      value={diffMode}
      aria-label="Diff layout"
      onValueChange={(value) => {
        diffMode = value === 'side-by-side' ? 'side-by-side' : 'unified';
      }}
    />
  {/if}
  <div class="icon-group">
    <IconButton label={linkCopied ? 'Link copied' : 'Copy link'} onclick={onCopyLink}>
      <Link />
    </IconButton>
    <IconButton label="Refresh this pull request" disabled={refreshDisabled} onclick={onRefresh}>
      <RefreshCw />
    </IconButton>
    <a
      class={buttonVariants({ variant: 'ghost', size: 'icon-sm' })}
      href={url}
      target="_blank"
      rel="noreferrer"
      aria-label="Open on GitHub"
      title="Open on GitHub"
    >
      <ExternalLink />
    </a>
  </div>
</div>

<style>
  .page-bar { display: flex; align-items: center; gap: var(--space-2); flex: none; padding: var(--space-2) var(--space-3); border-bottom: 1px solid var(--color-border); }
  .switch { display: inline-flex; align-items: center; gap: 2px; padding: 3px; border-radius: 999px; background: var(--color-muted); }
  .switch button { display: inline-flex; align-items: center; gap: 6px; height: 24px; padding: 0 12px; border: 0; border-radius: 999px; background: transparent; color: var(--color-text-3); font: inherit; font-size: var(--text-quiet); cursor: pointer; }
  .switch button:hover { color: var(--color-text); }
  .switch button.active { background: var(--color-secondary); color: var(--color-text); }
  .add { color: var(--color-good); }
  .del { color: var(--color-bad); }
  .switch .add, .switch .del { font-size: 12px; }
  .spacer { flex: 1; }
  .icon-group { display: flex; align-items: center; gap: 2px; padding: 2px; border-radius: 999px; background: var(--color-muted); }
</style>
