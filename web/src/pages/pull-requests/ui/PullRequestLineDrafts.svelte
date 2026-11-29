<script lang="ts">
  import { Button } from '@/shared/ui/button';
  import type { PullRequestReviewLine } from '../model/pullRequestFormat';

  interface Props {
    path: string;
    draftLines: readonly PullRequestReviewLine[];
    lineTarget: { path: string; side: 'LEFT' | 'RIGHT'; line: number } | null;
    lineBody: string;
    helperDrafting: boolean;
    onRemoveLine: (index: number) => void;
    onSaveLine: () => void;
    onDraftLine: () => void;
    onCancelLine: () => void;
  }

  let {
    path,
    draftLines,
    lineTarget,
    lineBody = $bindable(''),
    helperDrafting,
    onRemoveLine,
    onSaveLine,
    onDraftLine,
    onCancelLine
  }: Props = $props();
</script>

{#each draftLines as line, index (index)}
  {#if line.path === path}
    <div class="line-draft in-diff">
      <strong>Line {line.line}</strong>
      <span class="truncate">{line.body}</span>
      <Button variant="ghost" size="sm" onclick={() => onRemoveLine(index)}>Remove</Button>
    </div>
  {/if}
{/each}

{#if lineTarget?.path === path}
  <div class="composer in-diff" role="group" aria-label="Line comment">
    <strong>
      Comment on line {lineTarget.line} ({lineTarget.side === 'LEFT' ? 'old' : 'new'} side)
    </strong>
    <textarea
      aria-label="Line review comment"
      rows="3"
      placeholder="Write a comment for this line"
      bind:value={lineBody}
    ></textarea>
    <div class="composer-actions">
      <Button variant="secondary" size="sm" disabled={!lineBody.trim()} onclick={onSaveLine}>
        Add to review
      </Button>
      <Button variant="ghost" size="sm" disabled={helperDrafting} onclick={onDraftLine}>
        {helperDrafting ? 'Drafting…' : 'Draft with utility model'}
      </Button>
      <Button variant="ghost" size="sm" onclick={onCancelLine}>Cancel</Button>
    </div>
  </div>
{/if}

<style>
  .composer { display: flex; flex-direction: column; gap: var(--space-2); border-radius: 12px; background: var(--color-surface); padding: var(--space-3); }
  .composer strong { font-size: 12px; }
  .composer textarea { display: block; width: 100%; resize: none; min-height: 44px; background: transparent; border: 0; color: var(--color-text); padding: var(--space-1); font: var(--text-body)/1.5 inherit; }
  .composer-actions { display: flex; align-items: center; gap: var(--space-2); }
  .line-draft { display: flex; align-items: center; gap: var(--space-2); min-width: 0; font-size: var(--text-quiet); color: var(--color-text-2); }
  .line-draft strong { flex: none; font: 12px ui-monospace, monospace; color: var(--color-text-3); }
  .in-diff { margin: var(--space-2) var(--space-3); }
</style>
