<script lang="ts">
  import ArrowRight from '@lucide/svelte/icons/arrow-right';
  import GitCommitHorizontal from '@lucide/svelte/icons/git-commit-horizontal';
  import GitMerge from '@lucide/svelte/icons/git-merge';
  import GitPullRequest from '@lucide/svelte/icons/git-pull-request';
  import GitPullRequestClosed from '@lucide/svelte/icons/git-pull-request-closed';
  import GitPullRequestDraft from '@lucide/svelte/icons/git-pull-request-draft';
  import MessageSquare from '@lucide/svelte/icons/message-square';
  import type { SessionSummary } from '@/entities/session';
  import type {
    PullRequestCommentDto,
    PullRequestDetailDto,
    PullRequestSummaryDto
  } from '@/shared/api';
  import { backendClockStore, exactLocalTime, formatAge } from '@/shared/lib';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { MarkdownView } from '@/shared/ui/markdown-view';
  import * as Select from '@/shared/ui/select';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    activityRows,
    avatarUrl,
    mergeMethodLabel,
    prCheckTone,
    prState,
    repoName,
    summarizeChecks,
    type PullRequestMergeMethod,
    type PullRequestReviewLine
  } from '../model/pullRequestFormat';

  interface Props {
    pr: PullRequestSummaryDto;
    detail: PullRequestDetailDto | null;
    detailLoading: boolean;
    threads: readonly SessionSummary[];
    postedUrl: string;
    mergedUrl: string;
    posting: boolean;
    postUncertain: boolean;
    helperDrafting: boolean;
    draftSummary: string;
    draftLines: PullRequestReviewLine[];
    replyTarget: PullRequestCommentDto | null;
    replyBody: string;
    mergeMethod: PullRequestMergeMethod;
    canMerge: boolean;
    merging: boolean;
    mergeUncertain: boolean;
    mergeError: string;
    onDraftInput: () => void;
    onRemoveDraftLine: (index: number) => void;
    onPreviewPost: () => void;
    onDraftWithHelper: () => void;
    onCancelDraft: () => void;
    onStartReply: (comment: PullRequestCommentDto) => void;
    onCancelReply: () => void;
    onPreviewReply: () => void;
    onPreviewMerge: () => void;
  }

  let {
    pr,
    detail,
    detailLoading,
    threads,
    postedUrl,
    mergedUrl,
    posting,
    postUncertain,
    helperDrafting,
    draftSummary = $bindable(''),
    draftLines,
    replyTarget,
    replyBody = $bindable(''),
    mergeMethod = $bindable<PullRequestMergeMethod>('merge'),
    canMerge,
    merging,
    mergeUncertain,
    mergeError,
    onDraftInput,
    onRemoveDraftLine,
    onPreviewPost,
    onDraftWithHelper,
    onCancelDraft,
    onStartReply,
    onCancelReply,
    onPreviewReply,
    onPreviewMerge
  }: Props = $props();

  let mergeMenuOpen = $state(false);
  const headerState = $derived(prState(detail ?? pr));
  const activity = $derived(detail ? activityRows(detail) : []);
  const checkSummary = $derived(detail ? summarizeChecks(detail.checks ?? []) : 'No checks');

  function age(value: string): string {
    return formatAge(value, backendClockStore.nowMs);
  }
</script>

{#if mergeMenuOpen}
  <div
    class="dismiss-backdrop"
    data-occludes-chat
    aria-hidden="true"
    onpointerdown={(event) => {
      event.stopPropagation();
      mergeMenuOpen = false;
    }}
  ></div>
{/if}

{#snippet stateIcon(item: { isDraft: boolean; state: string }, size: number)}
  {@const tone = prState(item).tone}
  {#if tone === 'merged'}
    <GitMerge {size} aria-hidden="true" />
  {:else if tone === 'bad'}
    <GitPullRequestClosed {size} aria-hidden="true" />
  {:else if item.isDraft}
    <GitPullRequestDraft {size} aria-hidden="true" />
  {:else}
    <GitPullRequest {size} aria-hidden="true" />
  {/if}
{/snippet}

{#snippet avatar(login: string)}
  {#if login}
    <img
      class="avatar"
      src={avatarUrl(login)}
      alt=""
      width="20"
      height="20"
      loading="lazy"
      decoding="async"
      referrerpolicy="no-referrer"
    />
  {/if}
{/snippet}

<div class="summary-scroll">
  <div class="summary">
    <div class="summary-main">
      <div class="pr-kicker">
        {#if headerState.label}
          <span class="state-pill {headerState.tone}">
            {@render stateIcon(detail ?? pr, 13)}{headerState.label}
          </span>
        {/if}
        <span>{repoName(pr.repository)} #{pr.number}</span>
      </div>
      <h1 class="pr-title">{detail?.title || pr.title || `#${pr.number}`}</h1>
      <div class="pr-meta">
        {#if detail?.author || pr.author}
          {@render avatar(detail?.author || pr.author)}
          <strong>{detail?.author || pr.author}</strong>
        {/if}
        {#if detail?.createdAt}
          <span title={exactLocalTime(detail.createdAt)}>{age(detail.createdAt)} ago</span>
        {/if}
        {#if detail?.headBranch || pr.headBranch}
          <span aria-hidden="true">·</span>
          <span class="branches">
            {detail?.headBranch || pr.headBranch}
            <ArrowRight size={13} aria-hidden="true" />
            {detail?.baseBranch || pr.baseBranch}
          </span>
        {/if}
      </div>
      {#if detailLoading}
        <p class="notice"><WorkingSpinner size={12} /> Loading pull request…</p>
      {/if}
      {#if postedUrl}
        <p class="notice" role="status">
          Comment posted. <a href={postedUrl} target="_blank" rel="noreferrer">View it on GitHub</a>
        </p>
      {/if}
      {#if mergedUrl}
        <p class="notice" role="status">
          Pull request merged.
          <a href={mergedUrl} target="_blank" rel="noreferrer">View it on GitHub</a>
        </p>
      {/if}
      {#if detail}
        <div class="pr-body">
          <MarkdownView text={detail.body || 'No description.'} />
        </div>
        <section class="activity" aria-label="Activity">
          <h2>Activity</h2>
          {#each activity as row (row.key)}
            {#if row.kind === 'comment'}
              <div class="entry">
                <div class="entry-head">
                  {@render avatar(row.comment.author)}
                  <strong>{row.comment.author}</strong>
                  <span>{row.comment.path ? 'commented on' : 'commented'}</span>
                  {#if row.comment.path}
                    <code>{row.comment.path}{row.comment.line ? `:${row.comment.line}` : ''}</code>
                  {/if}
                  <span class="entry-age" title={exactLocalTime(row.at)}>{age(row.at)}</span>
                </div>
                <div class="entry-body">
                  <MarkdownView text={row.comment.body} />
                </div>
                {#if row.comment.path && row.comment.replyToId === null && detail.state === 'OPEN'}
                  <Button
                    variant="ghost"
                    size="sm"
                    class="mb-2 ml-9"
                    onclick={() => onStartReply(row.comment)}
                  >
                    Reply
                  </Button>
                {/if}
              </div>
            {:else if row.kind === 'review'}
              <div class="entry">
                <div class="entry-head">
                  {@render avatar(row.review.author)}
                  <strong>{row.review.author}</strong>
                  <span class="review-state">
                    {row.review.state.replaceAll('_', ' ').toLowerCase()}
                  </span>
                  <span class="entry-age" title={exactLocalTime(row.at)}>{age(row.at)}</span>
                </div>
                {#if row.review.body.trim()}
                  <div class="entry-body">
                    <MarkdownView text={row.review.body} />
                  </div>
                {/if}
              </div>
            {:else}
              <div class="event">
                <span class="event-icon {row.kind}">
                  {#if row.kind === 'commit'}
                    <GitCommitHorizontal size={15} aria-hidden="true" />
                  {:else if row.kind === 'merged'}
                    <GitMerge size={15} aria-hidden="true" />
                  {:else if row.kind === 'closed'}
                    <GitPullRequestClosed size={15} aria-hidden="true" />
                  {:else}
                    <GitPullRequest size={15} aria-hidden="true" />
                  {/if}
                </span>
                <span class="event-text">
                  {#if row.kind === 'commit'}
                    {row.headline}
                  {:else if row.kind === 'opened'}
                    {row.author} opened this pull request
                  {:else if row.kind === 'merged'}
                    {row.author || 'Someone'} merged this pull request
                  {:else}
                    This pull request was closed
                  {/if}
                </span>
                {#if row.kind === 'commit'}
                  <code class="oid">{row.oid.slice(0, 7)}</code>
                  {@render avatar(row.author)}
                {/if}
                <span class="entry-age" title={exactLocalTime(row.at)}>{age(row.at)}</span>
              </div>
            {/if}
          {/each}

          {#if replyTarget}
            <div class="composer">
              <strong>Reply to {replyTarget.author} on {replyTarget.path}:{replyTarget.line}</strong>
              <textarea aria-label="Review reply" rows="3" bind:value={replyBody}></textarea>
              <div class="composer-actions">
                <Button variant="ghost" size="sm" onclick={onCancelReply}>Cancel</Button>
                <Button
                  variant="secondary"
                  size="sm"
                  disabled={!replyBody.trim() || posting || postUncertain}
                  onclick={onPreviewReply}
                >
                  Reply
                </Button>
              </div>
            </div>
          {/if}
        </section>

        <section class="composer" aria-label="Comment">
          <textarea
            aria-label="Comment"
            rows="2"
            placeholder="Leave a comment"
            bind:value={draftSummary}
            oninput={onDraftInput}
          ></textarea>
          {#each draftLines as line, index (index)}
            <div class="line-draft">
              <strong>{line.path}:{line.line}</strong>
              <span class="truncate">{line.body}</span>
              <Button variant="ghost" size="sm" onclick={() => onRemoveDraftLine(index)}>
                Remove
              </Button>
            </div>
          {/each}
          <div class="composer-actions">
            <Button
              variant="secondary"
              size="sm"
              disabled={!draftSummary.trim() || posting || postUncertain}
              onclick={onPreviewPost}
            >
              {draftLines.length
                ? `Post review · ${draftLines.length} line ${draftLines.length === 1 ? 'comment' : 'comments'}`
                : 'Comment'}
            </Button>
            <Button variant="ghost" size="sm" disabled={helperDrafting} onclick={onDraftWithHelper}>
              {helperDrafting ? 'Drafting…' : 'Draft with utility model'}
            </Button>
            {#if draftSummary.trim() || draftLines.length}
              <Button variant="ghost" size="sm" onclick={onCancelDraft}>Discard</Button>
            {/if}
          </div>
        </section>

        {#if detail.state === 'OPEN'}
          <section class="merge-card" aria-label="Merge pull request">
            <div class="merge-fact">
              <span
                class:merge-good={detail.checks.length > 0 &&
                  detail.checks.every((check) => prCheckTone(check) === 'good')}
                aria-hidden="true"
              >
                {detail.checks.length > 0 &&
                detail.checks.every((check) => prCheckTone(check) === 'good')
                  ? '✓'
                  : '•'}
              </span>
              {detail.checks.length === 0
                ? 'No checks reported'
                : `${detail.checks.filter((check) => prCheckTone(check) === 'good').length} of ${detail.checks.length} checks successful`}
            </div>
            <div class="merge-fact">
              <span class:merge-good={detail.mergeable === 'MERGEABLE'} aria-hidden="true">
                {detail.mergeable === 'MERGEABLE' ? '✓' : '•'}
              </span>
              {detail.mergeable === 'MERGEABLE'
                ? 'This branch has no conflicts with the base branch.'
                : detail.mergeable === 'CONFLICTING'
                  ? 'This branch has conflicts with the base branch.'
                  : 'GitHub is still checking whether this branch can merge.'}
            </div>
            <div class="merge-controls">
              <Button size="sm" disabled={!canMerge} onclick={onPreviewMerge}>
                {#if merging}
                  <WorkingSpinner size={12} /> Merging…
                {:else}
                  Merge pull request
                {/if}
              </Button>
              <span>using</span>
              <Select.Root
                type="single"
                bind:open={mergeMenuOpen}
                value={mergeMethod}
                disabled={merging}
                onValueChange={(value) => {
                  mergeMethod = value as PullRequestMergeMethod;
                }}
              >
                <Select.Trigger size="sm" aria-label="Merge method">
                  {mergeMethodLabel(mergeMethod)}
                </Select.Trigger>
                <Select.Content>
                  <Select.Item value="merge" label="Create merge commit" />
                  <Select.Item value="squash" label="Squash and merge" />
                  <Select.Item value="rebase" label="Rebase and merge" />
                </Select.Content>
              </Select.Root>
            </div>
            {#if detail.isDraft}
              <p class="merge-note">Mark this draft ready for review on GitHub before merging.</p>
            {/if}
            {#if mergeUncertain}
              <p class="merge-note">
                Refresh this PR to check whether the merge completed before trying again.
              </p>
            {/if}
            {#if mergeError}
              <p class="merge-note error" role="alert">{mergeError}</p>
            {/if}
          </section>
        {/if}
      {/if}
    </div>

    {#if detail}
      <aside class="summary-side" aria-label="Pull request facts">
        <section>
          <h3>Threads</h3>
          {#each threads as thread (thread.id)}
            <button
              type="button"
              class="side-row"
              onclick={() =>
                workbenchNavigationStore.jumpToSession({
                  id: thread.id,
                  machine: thread.machine,
                  title: thread.title
                })}
            >
              <MessageSquare size={15} aria-hidden="true" />
              <span class="truncate">{thread.title || 'Untitled session'}</span>
            </button>
          {:else}
            <p class="side-empty">No threads</p>
          {/each}
        </section>
        <section>
          <h3>Comments</h3>
          {#each detail.comments as comment (comment.id)}
            <p class="side-row">
              {@render avatar(comment.author)}
              <span class="truncate"><strong>{comment.author}</strong> {comment.body}</span>
            </p>
          {:else}
            <p class="side-empty">No comments</p>
          {/each}
        </section>
        <section>
          <h3>Reviews</h3>
          {#each detail.reviews as review, index (index)}
            <p class="side-row">
              {@render avatar(review.author)}
              <strong>{review.author}</strong>
              <span class="side-meta">{review.state.replaceAll('_', ' ').toLowerCase()}</span>
            </p>
          {:else}
            <p class="side-empty">No reviews</p>
          {/each}
          {#if detail.reviewers.length}
            <p class="side-empty">Requested: {detail.reviewers.join(', ')}</p>
          {/if}
        </section>
        <section>
          <div class="side-head">
            <h3>Checks</h3>
            <span class="side-meta">{checkSummary}</span>
          </div>
          {#each detail.checks as check, index (index)}
            <p class="side-row">
              <i class="check-dot {prCheckTone(check)}" aria-hidden="true"></i>
              <span class="truncate">{check.name || 'Check'}</span>
              {#if check.url}
                <a class="side-meta" href={check.url} target="_blank" rel="noreferrer">
                  {(check.conclusion || check.status || 'unknown').replaceAll('_', ' ').toLowerCase()}
                </a>
              {:else}
                <span class="side-meta">
                  {(check.conclusion || check.status || 'unknown').replaceAll('_', ' ').toLowerCase()}
                </span>
              {/if}
            </p>
          {/each}
        </section>
      </aside>
    {/if}
  </div>
</div>

<style>
  .notice { font-size: var(--text-quiet); color: var(--color-text-3); margin: var(--space-3) 0; }
  .notice a { color: var(--color-accent); }
  .summary-scroll { flex: 1; min-height: 0; overflow: auto; }
  .summary { display: grid; grid-template-columns: minmax(0, 760px) minmax(220px, 300px); gap: var(--space-5); align-items: start; padding: var(--space-3) var(--space-5) var(--space-5) 40px; }
  .summary-main { min-width: 0; }
  .pr-kicker { display: flex; align-items: center; gap: var(--space-2); font-size: var(--text-quiet); color: var(--color-text-3); }
  .state-pill { display: inline-flex; align-items: center; gap: 5px; border-radius: 8px; padding: 3px 9px; font-size: var(--text-quiet); background: var(--color-elevated); color: var(--color-text-2); }
  .state-pill.good { background: var(--color-good-bg); color: var(--color-good); }
  .state-pill.bad { background: var(--color-bad-bg); color: var(--color-bad); }
  .state-pill.merged { background: color-mix(in srgb, var(--color-merged) 16%, transparent); color: var(--color-merged); }
  .pr-title { font-size: 18px; font-weight: 600; line-height: 1.3; margin: var(--space-2) 0 var(--space-1); overflow-wrap: anywhere; }
  .pr-meta { display: flex; flex-wrap: wrap; align-items: center; gap: var(--space-2); font-size: var(--text-quiet); color: var(--color-text-3); }
  .pr-meta strong { color: var(--color-text); font-weight: 500; }
  .branches { display: inline-flex; align-items: center; gap: var(--space-2); }
  code { font: 12px ui-monospace, monospace; color: var(--color-text-2); }
  .avatar { width: 20px; height: 20px; flex: none; border-radius: 50%; background: var(--color-elevated); }
  .pr-body { margin-top: var(--space-3); font-size: var(--text-body); overflow-wrap: anywhere; }
  .activity { margin-top: var(--space-4); padding-top: var(--space-4); border-top: 1px solid var(--color-border); }
  .activity h2 { font-size: 15px; font-weight: 600; margin: 0 0 var(--space-2); }
  .event, .entry { border-radius: 12px; background: var(--color-surface); margin-bottom: var(--space-2); font-size: var(--text-body); }
  .event { display: flex; align-items: center; gap: var(--space-3); min-height: 38px; padding: var(--space-2) var(--space-3); }
  .event-icon { display: flex; flex: none; color: var(--color-text-3); }
  .event-icon.opened { color: var(--color-good); }
  .event-icon.merged { color: var(--color-merged); }
  .event-icon.closed { color: var(--color-bad); }
  .event-text { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .oid { color: var(--color-text-3); }
  .entry-age { flex: none; margin-left: auto; font-size: 12px; color: var(--color-text-3); }
  .event .entry-age { margin-left: 0; }
  .entry { overflow: hidden; }
  .entry-head { display: flex; flex-wrap: wrap; align-items: center; gap: var(--space-2); padding: var(--space-2) var(--space-3); font-size: var(--text-quiet); color: var(--color-text-3); }
  .entry-head strong { color: var(--color-text); font-weight: 500; }
  .entry-body { padding: 0 var(--space-3) var(--space-3) 40px; overflow-wrap: anywhere; }
  .review-state { text-transform: capitalize; }
  .composer { display: flex; flex-direction: column; gap: var(--space-2); margin-top: var(--space-4); border-radius: 12px; background: var(--color-surface); padding: var(--space-3); }
  .composer strong { font-size: 12px; }
  .composer textarea { display: block; width: 100%; resize: none; min-height: 44px; background: transparent; border: 0; color: var(--color-text); padding: var(--space-1); font: var(--text-body)/1.5 inherit; }
  .composer textarea:focus-visible { outline: none; }
  .composer:focus-within { box-shadow: 0 0 0 1px var(--color-focus); }
  .composer-actions { display: flex; align-items: center; gap: var(--space-2); }
  .line-draft { display: flex; align-items: center; gap: var(--space-2); min-width: 0; font-size: var(--text-quiet); color: var(--color-text-2); }
  .line-draft strong { flex: none; font: 12px ui-monospace, monospace; color: var(--color-text-3); }
  .merge-card { margin-top: var(--space-4); border-radius: 12px; background: var(--color-surface); overflow: hidden; font-size: var(--text-quiet); }
  .merge-fact { display: flex; align-items: center; gap: var(--space-3); margin: 0; padding: var(--space-3) var(--space-4); border-bottom: 1px solid var(--color-border); }
  .merge-fact span { color: var(--color-text-3); font-size: 15px; }
  .merge-fact span.merge-good { color: var(--color-good); }
  .merge-controls { display: flex; flex-wrap: wrap; align-items: center; gap: var(--space-2); padding: var(--space-3) var(--space-4); }
  .merge-controls span { color: var(--color-text-2); }
  .merge-note { margin: 0; padding: 0 var(--space-4) var(--space-3); color: var(--color-text-3); }
  .merge-note.error { color: var(--color-bad); }
  .summary-side { position: sticky; top: var(--space-4); display: flex; flex-direction: column; font-size: var(--text-quiet); }
  .summary-side section { padding: var(--space-3) 0; border-bottom: 1px solid var(--color-border); }
  .summary-side section:first-child { padding-top: 0; }
  .summary-side section:last-child { border-bottom: 0; }
  .summary-side h3 { font-size: var(--text-quiet); font-weight: 400; color: var(--color-text-3); margin: 0 0 var(--space-2); }
  .side-head { display: flex; align-items: baseline; justify-content: space-between; }
  .side-head h3 { margin: 0; }
  .side-head .side-meta { text-transform: none; }
  .side-row { display: flex; align-items: center; gap: var(--space-2); width: 100%; min-width: 0; margin: 0; padding: var(--space-1) 0; border: 0; background: transparent; color: var(--color-text); font: inherit; text-align: left; }
  button.side-row { cursor: pointer; border-radius: 8px; }
  button.side-row:hover { background: var(--color-hover); }
  button.side-row:focus-visible { outline: 2px solid var(--color-focus); }
  .side-row strong { font-weight: 500; }
  .side-meta { margin-left: auto; flex: none; color: var(--color-text-3); text-transform: capitalize; }
  .side-empty { margin: 0; color: var(--color-text-3); }
  .check-dot { width: 8px; height: 8px; flex: none; border-radius: 50%; background: var(--color-attention); }
  .check-dot.good { background: var(--color-good); }
  .check-dot.bad { background: var(--color-bad); }
  @container (max-width: 1180px) {
    .summary { grid-template-columns: minmax(0, 1fr); padding-left: var(--space-5); }
    .summary-side { position: static; }
  }
</style>
