<script lang="ts">
  import { Button } from '@/shared/ui/button';
  import {
    mergeMethodLabel,
    type PendingPullRequestMerge,
    type PendingPullRequestReview
  } from '../model/pullRequestFormat';

  interface Props {
    selectedRepository: string;
    selectedNumber: number | null;
    hasDraftComment: boolean;
    pendingReview: PendingPullRequestReview | null;
    pendingComment: { body: string } | null;
    pendingReply: { commentId: number; body: string; headSha: string } | null;
    pendingMerge: PendingPullRequestMerge | null;
    onCancelReview: () => void;
    onConfirmReview: () => void;
    onCancelComment: () => void;
    onConfirmComment: () => void;
    onCancelReply: () => void;
    onConfirmReply: () => void;
    onCancelMerge: () => void;
    onConfirmMerge: () => void;
  }

  let {
    selectedRepository,
    selectedNumber,
    hasDraftComment,
    pendingReview,
    pendingComment,
    pendingReply,
    pendingMerge,
    onCancelReview,
    onConfirmReview,
    onCancelComment,
    onConfirmComment,
    onCancelReply,
    onConfirmReply,
    onCancelMerge,
    onConfirmMerge
  }: Props = $props();

  function dismissAny(): void {
    if (pendingReview) onCancelReview();
    else if (pendingComment) onCancelComment();
    else if (pendingReply) onCancelReply();
    else if (pendingMerge) onCancelMerge();
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (
      event.key === 'Escape' &&
      (pendingReview || pendingComment || pendingReply || pendingMerge)
    ) {
      event.stopPropagation();
      dismissAny();
    }
  }}
/>

{#if pendingReview}
  <div
    class="confirm-backdrop"
    data-occludes-chat
    role="presentation"
    onpointerdown={(event) => {
      if (event.target === event.currentTarget) onCancelReview();
    }}
  >
    <div class="confirm-review" data-occludes-chat role="dialog" aria-modal="true" aria-label="Confirm review">
      <h3>Post this review?</h3>
      <p>
        <strong>{pendingReview.repository} #{pendingReview.number}</strong> · head
        {pendingReview.expectedHeadSha.slice(0, 10)}
      </p>
      <pre>{pendingReview.body}</pre>
      {#each pendingReview.comments as line, index (index)}
        <p><strong>{line.path}:{line.line}</strong> {line.body}</p>
      {/each}
      <p>GitHub will notify participants. Assembly will check the PR head again before posting.</p>
      <div class="confirm-actions">
        <Button variant="ghost" size="sm" onclick={onCancelReview}>Cancel</Button>
        <Button size="sm" onclick={onConfirmReview}>Post to GitHub</Button>
      </div>
    </div>
  </div>
{/if}

{#if pendingComment}
  <div
    class="confirm-backdrop"
    data-occludes-chat
    role="presentation"
    onpointerdown={(event) => {
      if (event.target === event.currentTarget) onCancelComment();
    }}
  >
    <div class="confirm-review" data-occludes-chat role="dialog" aria-modal="true" aria-label="Confirm comment">
      <h3>Post this comment?</h3>
      <p><strong>{selectedRepository} #{selectedNumber}</strong></p>
      <pre>{pendingComment.body}</pre>
      <p>GitHub will notify participants.</p>
      <div class="confirm-actions">
        <Button variant="ghost" size="sm" onclick={onCancelComment}>Cancel</Button>
        <Button size="sm" onclick={onConfirmComment}>Post to GitHub</Button>
      </div>
    </div>
  </div>
{/if}

{#if pendingReply}
  <div
    class="confirm-backdrop"
    data-occludes-chat
    role="presentation"
    onpointerdown={(event) => {
      if (event.target === event.currentTarget) onCancelReply();
    }}
  >
    <div class="confirm-review" data-occludes-chat role="dialog" aria-modal="true" aria-label="Confirm review reply">
      <h3>Post this reply?</h3>
      <p>
        <strong>{selectedRepository} #{selectedNumber}</strong> · comment {pendingReply.commentId}
      </p>
      <pre>{pendingReply.body}</pre>
      <p>GitHub will notify participants. Assembly will check the PR head again before posting.</p>
      <div class="confirm-actions">
        <Button variant="ghost" size="sm" onclick={onCancelReply}>Cancel</Button>
        <Button size="sm" onclick={onConfirmReply}>Post reply to GitHub</Button>
      </div>
    </div>
  </div>
{/if}

{#if pendingMerge}
  <div
    class="confirm-backdrop"
    data-occludes-chat
    role="presentation"
    onpointerdown={(event) => {
      if (event.target === event.currentTarget) onCancelMerge();
    }}
  >
    <div
      class="confirm-review"
      data-occludes-chat
      role="dialog"
      aria-modal="true"
      aria-label="Confirm pull request merge"
    >
      <h3>Merge this pull request?</h3>
      <p><strong>{pendingMerge.repository} #{pendingMerge.number}</strong> · {pendingMerge.title}</p>
      <p>
        <code>{pendingMerge.headBranch}</code> into <code>{pendingMerge.baseBranch}</code> using
        {mergeMethodLabel(pendingMerge.method)}.
      </p>
      <p>
        Head {pendingMerge.expectedHeadSha.slice(0, 10)} · base
        {pendingMerge.expectedBaseSha.slice(0, 10)}
      </p>
      {#if hasDraftComment}
        <p>Your unposted comment will be cleared if the merge succeeds.</p>
      {/if}
      <p>
        Assembly checks the PR again before asking GitHub to merge it. GitHub enforces the
        repository's merge rules.
      </p>
      <div class="confirm-actions">
        <Button variant="ghost" size="sm" onclick={onCancelMerge}>Cancel</Button>
        <Button size="sm" onclick={onConfirmMerge}>Merge on GitHub</Button>
      </div>
    </div>
  </div>
{/if}

<style>
  .confirm-backdrop {
    position: fixed;
    inset: 0;
    z-index: 1000;
    display: grid;
    place-items: center;
    background: var(--color-scrim);
  }
  .confirm-review {
    width: min(680px, calc(100vw - 40px));
    max-height: calc(100vh - 40px);
    overflow: auto;
    border-radius: 16px;
    background: var(--color-popover);
    box-shadow: 0 20px 70px rgba(0, 0, 0, 0.45);
    padding: var(--space-5);
  }
  .confirm-review h3 {
    font-size: var(--text-heading);
    margin: 0 0 var(--space-3);
  }
  .confirm-review p {
    font-size: var(--text-quiet);
    color: var(--color-text-3);
  }
  .confirm-review pre {
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    font: 12px/1.5 ui-monospace, monospace;
    border: 1px solid var(--color-border);
    border-radius: 8px;
    padding: var(--space-3);
    max-height: 250px;
    overflow: auto;
  }
  .confirm-actions {
    display: flex;
    justify-content: flex-end;
    gap: var(--space-2);
    margin-top: var(--space-3);
  }
</style>
