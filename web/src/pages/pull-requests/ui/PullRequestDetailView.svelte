<script lang="ts">
  import { onDestroy, untrack } from 'svelte';
  import {
    resolveExpectedSourceForTarget,
    type DiffMode,
    type GitDiffRecord
  } from '@/entities/git-repository';
  import { sessionDirectoryStore } from '@/entities/session';
  import { MultiFileDiff } from '@/features/diff-viewer';
  import {
    fetchPullRequestDetail,
    fetchPullRequestFile,
    isSocketAbort,
    type PullRequestCommentDto,
    type PullRequestDetailDto,
    type PullRequestSummaryDto,
    type ReviewDraftDto
  } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import {
    workbenchNavigationStore,
    workbenchTargetSessionField,
    type WorkbenchTarget
  } from '@/shared/routing';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { launchPullRequestAction } from '../model/pullRequestActions';
  import type {
    PendingPullRequestMerge,
    PendingPullRequestReview,
    PullRequestMergeMethod,
    PullRequestReviewLine
  } from '../model/pullRequestFormat';
  import PullRequestConfirmDialogs from './PullRequestConfirmDialogs.svelte';
  import PullRequestDetailBar from './PullRequestDetailBar.svelte';
  import PullRequestLineDrafts from './PullRequestLineDrafts.svelte';
  import PullRequestSummaryView from './PullRequestSummaryView.svelte';

  interface Props {
    pr: PullRequestSummaryDto;
    target: WorkbenchTarget | null;
    resolveProjectId: (repository: string) => string | null;
    onBack: () => void;
    onMerged: (repository: string, number: number) => void;
  }

  let { pr, target, resolveProjectId, onBack, onMerged }: Props = $props();

  let detail = $state<PullRequestDetailDto | null>(null);
  let detailLoading = $state(false);
  let detailError = $state<string | null>(null);
  let detailGeneration = 0;
  let page = $state<'summary' | 'changes'>('summary');
  let diffMode = $state<DiffMode>('unified');
  let expandedPatches = $state<Record<string, string>>({});
  let diffView = $state<MultiFileDiff | null>(null);
  let viewedFiles = $state<Record<string, true>>({});
  let draftLines = $state<PullRequestReviewLine[]>([]);
  let lineTarget = $state<{ path: string; side: 'LEFT' | 'RIGHT'; line: number } | null>(null);
  let lineBody = $state('');
  let pendingComment = $state<{ body: string } | null>(null);
  let linkCopied = $state(false);
  let draftSummary = $state('');
  let draftHeadSha = $state('');
  let pendingReview = $state<PendingPullRequestReview | null>(null);
  let posting = $state(false);
  let postUncertain = $state(false);
  let postedUrl = $state('');
  let helperDrafting = $state(false);
  let replyTarget = $state<PullRequestCommentDto | null>(null);
  let replyBody = $state('');
  let pendingReply = $state<{ commentId: number; body: string; headSha: string } | null>(null);
  let mergeMethod = $state<PullRequestMergeMethod>('merge');
  let pendingMerge = $state<PendingPullRequestMerge | null>(null);
  let merging = $state(false);
  let mergeUncertain = $state(false);
  let mergeError = $state('');
  let mergedUrl = $state('');

  const detailScope = createAbortScope();
  let activeOp: { dispose: () => void } | null = null;

  onDestroy(() => {
    detailScope.dispose();
    activeOp?.dispose();
    activeOp = null;
  });

  const prKey = $derived(`${pr.repository}\n${pr.number}`);
  const changeTotals = $derived(
    detail
      ? detail.files.reduce(
          (sum, file) => ({
            additions: sum.additions + file.additions,
            deletions: sum.deletions + file.deletions
          }),
          { additions: 0, deletions: 0 }
        )
      : null
  );
  const changedFiles = $derived<GitDiffRecord[]>(
    detail
      ? detail.files.map((file) => ({
          relativePath: file.path,
          status: file.status,
          diff: expandedPatches[file.path] ?? file.patch ?? '',
          isBinary: false,
          originalContent: null,
          modifiedContent: null
        }))
      : []
  );
  const threads = $derived.by(() => {
    if (!detail) return [];
    const branch = detail.headBranch;
    return sessionDirectoryStore.list.filter(
      (session) =>
        (session.branch && session.branch === branch) ||
        (session.title && session.title.includes(`#${detail!.number}`))
    );
  });
  const canMerge = $derived(
    detail?.state === 'OPEN' &&
      !detail.isDraft &&
      detail.mergeable === 'MERGEABLE' &&
      !detailLoading &&
      !posting &&
      !merging &&
      !mergeUncertain
  );

  function sessionField(): string | null {
    return target ? workbenchTargetSessionField(target) : null;
  }

  function cancelDraft(): void {
    draftSummary = '';
    draftHeadSha = '';
    pendingReview = null;
    draftLines = [];
    lineTarget = null;
    lineBody = '';
  }

  function resetAll(): void {
    activeOp?.dispose();
    activeOp = null;
    cancelDraft();
    viewedFiles = {};
    pendingComment = null;
    replyTarget = null;
    replyBody = '';
    pendingReply = null;
    pendingMerge = null;
    mergedUrl = '';
    mergeError = '';
    mergeMethod = 'merge';
    postedUrl = '';
    page = 'summary';
    linkCopied = false;
  }

  async function loadDetail(item: PullRequestSummaryDto): Promise<void> {
    const current = ++detailGeneration;
    const signal = detailScope.next();
    const previousHeadSha = detail?.headSha;
    detail = null;
    detailError = null;
    detailLoading = true;
    postUncertain = false;
    mergeUncertain = false;
    mergeError = '';
    expandedPatches = {};
    diffView?.reset();
    try {
      const projectId = resolveProjectId(item.repository);
      const expectedSource = projectId ? null : await resolveExpectedSourceForTarget(target, signal);
      if (current !== detailGeneration || signal.aborted) return;
      const result = await fetchPullRequestDetail(
        { session: projectId ? null : sessionField(), projectId, number: item.number, expectedSource },
        { signal, key: `git:pr:${item.repository}:${item.number}` }
      );
      if (current !== detailGeneration || signal.aborted) return;
      detail = result;
      if (draftHeadSha && draftHeadSha !== result.headSha) {
        cancelDraft();
        detailError =
          'The PR changed. Your unposted comment was cleared; look at the new changes before commenting.';
      }
      if (replyTarget && previousHeadSha !== result.headSha) {
        replyTarget = null;
        replyBody = '';
        pendingReply = null;
      }
      if (result.state !== 'OPEN') {
        draftLines = [];
        lineTarget = null;
        lineBody = '';
      }
    } catch (reason) {
      if (current === detailGeneration && !signal.aborted && !isSocketAbort(reason)) {
        detailError = reason instanceof Error ? reason.message : String(reason);
      }
    } finally {
      if (current === detailGeneration) detailLoading = false;
    }
  }

  $effect(() => {
    const key = prKey;
    void key;
    const currentPr = untrack(() => pr);
    untrack(() => {
      resetAll();
      void loadDetail(currentPr);
    });
  });

  async function loadFullText(path: string): Promise<void> {
    const loadedPr = detail;
    if (!loadedPr) return;
    const projectId = resolveProjectId(loadedPr.repository);
    try {
      const expectedSource = projectId ? null : await resolveExpectedSourceForTarget(target);
      const res = await fetchPullRequestFile({
        session: projectId ? null : sessionField(),
        projectId,
        number: loadedPr.number,
        path,
        baseSha: loadedPr.baseSha,
        headSha: loadedPr.headSha,
        expectedSource
      });
      if (detail !== loadedPr) return;
      if (res.patch) expandedPatches = { ...expandedPatches, [path]: res.patch };
    } catch (reason) {
      if (detail === loadedPr) {
        detailError = reason instanceof Error ? reason.message : String(reason);
      }
    }
  }

  function runOp(
    action: 'comment' | 'reply' | 'review' | 'merge' | 'draftReview',
    loadedPr: PullRequestDetailDto,
    args: Record<string, unknown>,
    onSucceeded: (result: unknown) => void,
    onFailed: (message: string, uncertain: boolean) => void
  ): void {
    activeOp?.dispose();
    const gen = detailGeneration;
    activeOp = launchPullRequestAction(
      action,
      {
        pr: loadedPr,
        target,
        projectId: resolveProjectId(loadedPr.repository),
        isCurrent: () => gen === detailGeneration
      },
      args,
      {
        onSucceeded(result) {
          activeOp = null;
          onSucceeded(result);
        },
        onFailed(message, uncertain) {
          activeOp = null;
          onFailed(message, uncertain);
        }
      }
    );
  }

  function draftWithHelper(mode: 'overall' | 'line'): void {
    const loadedPr = detail;
    if (!loadedPr || helperDrafting) return;
    helperDrafting = true;
    detailError = null;
    runOp(
      'draftReview',
      loadedPr,
      { number: loadedPr.number, expectedHead: loadedPr.headSha },
      (result) => {
        helperDrafting = false;
        if (detail?.headSha !== loadedPr.headSha) return;
        const drafted = (result ?? {}) as Partial<ReviewDraftDto>;
        draftHeadSha = loadedPr.headSha;
        if (mode === 'line' && lineTarget) {
          const matched = drafted.comments?.find((c) => c.path === lineTarget?.path);
          lineBody = (matched?.body ?? drafted.body ?? '').trim();
        } else {
          draftSummary = (drafted.body ?? '').trim();
          if (drafted.comments?.length) {
            draftLines = drafted.comments.map((c) => ({
              path: c.path,
              line: c.line,
              side: c.side === 'LEFT' ? 'LEFT' : 'RIGHT',
              body: c.body
            }));
          }
        }
      },
      (message) => {
        helperDrafting = false;
        detailError = message;
      }
    );
  }

  function startLineDraft(path: string, side: 'LEFT' | 'RIGHT', line: number): void {
    lineTarget = { path, side, line };
    lineBody = '';
  }

  function saveLineDraft(): void {
    if (!detail || !lineTarget || !lineBody.trim()) return;
    draftHeadSha = detail.headSha;
    draftLines = [...draftLines, { ...lineTarget, body: lineBody.trim() }];
    lineTarget = null;
    lineBody = '';
  }

  function previewPost(): void {
    if (!detail || !draftSummary.trim() || posting || postUncertain) return;
    postedUrl = '';
    if (draftLines.length === 0) {
      pendingComment = { body: draftSummary.trim() };
      return;
    }
    pendingReview = {
      repository: detail.repository,
      number: detail.number,
      expectedHeadSha: draftHeadSha || detail.headSha,
      body: draftSummary.trim(),
      comments: draftLines.map((l) => ({ ...l, body: l.body.trim() })).filter((l) => l.body)
    };
  }

  function postToGithub(
    action: 'comment' | 'review' | 'reply',
    loadedPr: PullRequestDetailDto,
    args: Record<string, unknown>,
    onDone: () => void
  ): void {
    posting = true;
    detailError = null;
    runOp(
      action,
      loadedPr,
      args,
      (result) => {
        posting = false;
        postedUrl = typeof result === 'string' ? result : loadedPr.url;
        onDone();
        void loadDetail(pr);
      },
      (message, uncertain) => {
        posting = false;
        detailError = message;
        postUncertain = uncertain || /uncertain|not confirmed/i.test(message);
      }
    );
  }

  function confirmComment(): void {
    if (!detail || !pendingComment || posting) return;
    const body = pendingComment.body;
    pendingComment = null;
    postToGithub('comment', detail, { number: detail.number, expectedHead: detail.headSha, body }, cancelDraft);
  }

  function confirmReview(): void {
    if (!detail || !pendingReview || posting) return;
    const s = pendingReview;
    pendingReview = null;
    postToGithub(
      'review',
      detail,
      { number: s.number, expectedHead: s.expectedHeadSha, body: s.body, comments: s.comments },
      cancelDraft
    );
  }

  function previewReply(): void {
    if (!detail || !replyTarget || !replyBody.trim() || posting || postUncertain) return;
    postedUrl = '';
    pendingReply = { commentId: Number(replyTarget.id), body: replyBody.trim(), headSha: detail.headSha };
  }

  function confirmReply(): void {
    if (!detail || !pendingReply || posting) return;
    const r = pendingReply;
    pendingReply = null;
    postToGithub(
      'reply',
      detail,
      { number: detail.number, expectedHead: r.headSha, commentId: r.commentId, body: r.body },
      () => {
        replyTarget = null;
        replyBody = '';
      }
    );
  }

  function previewMerge(): void {
    if (!detail || !canMerge) return;
    pendingMerge = {
      repository: detail.repository,
      number: detail.number,
      title: detail.title,
      headBranch: detail.headBranch,
      baseBranch: detail.baseBranch,
      expectedHeadSha: detail.headSha,
      expectedBaseSha: detail.baseSha,
      method: mergeMethod
    };
  }

  function confirmMerge(): void {
    if (!detail || !pendingMerge || merging || posting) return;
    const loadedPr = detail;
    const request = pendingMerge;
    pendingMerge = null;
    merging = true;
    mergeError = '';
    mergedUrl = '';
    runOp(
      'merge',
      loadedPr,
      {
        number: request.number,
        method: request.method,
        expectedHead: request.expectedHeadSha,
        expectedBase: request.expectedBaseSha
      },
      (result) => {
        merging = false;
        mergedUrl = typeof result === 'string' ? result : loadedPr.url;
        cancelDraft();
        onMerged(request.repository, request.number);
        void loadDetail(pr);
      },
      (message, uncertain) => {
        merging = false;
        mergeError = message;
        mergeUncertain = uncertain || /uncertain/i.test(message);
      }
    );
  }

  async function copyLink(url: string): Promise<void> {
    if (typeof navigator === 'undefined' || !navigator.clipboard) return;
    try {
      await navigator.clipboard.writeText(url);
      linkCopied = true;
    } catch {
      // Clipboard permission denied or unavailable; leave linkCopied false.
    }
  }

  function openFile(path: string, line: number | null): void {
    if (!target) return;
    workbenchNavigationStore.openFile({
      target,
      path,
      line: line && line > 0 ? line : undefined
    });
  }
</script>

{#snippet lineDrafts(path: string)}
  <PullRequestLineDrafts
    {path}
    {draftLines}
    {lineTarget}
    bind:lineBody
    {helperDrafting}
    onRemoveLine={(index) => (draftLines = draftLines.filter((_, row) => row !== index))}
    onSaveLine={saveLineDraft}
    onDraftLine={() => draftWithHelper('line')}
    onCancelLine={() => {
      lineTarget = null;
      lineBody = '';
    }}
  />
{/snippet}

<PullRequestDetailBar
  url={pr.url}
  bind:page
  bind:diffMode
  {changeTotals}
  {linkCopied}
  refreshDisabled={detailLoading || posting}
  {onBack}
  onCopyLink={() => void copyLink(pr.url)}
  onRefresh={() => void loadDetail(pr)}
/>

{#if detailError}
  <p class="notice error" role="alert">{detailError}</p>
{/if}

{#if page === 'summary'}
  <PullRequestSummaryView
    {pr}
    {detail}
    {detailLoading}
    {threads}
    {postedUrl}
    {mergedUrl}
    {posting}
    {postUncertain}
    {helperDrafting}
    bind:draftSummary
    {draftLines}
    {replyTarget}
    bind:replyBody
    bind:mergeMethod
    {canMerge}
    {merging}
    {mergeUncertain}
    {mergeError}
    onDraftInput={() => {
      if (detail && draftSummary.trim()) draftHeadSha = detail.headSha;
    }}
    onRemoveDraftLine={(index) => {
      draftLines = draftLines.filter((_, row) => row !== index);
    }}
    onPreviewPost={previewPost}
    onDraftWithHelper={() => draftWithHelper('overall')}
    onCancelDraft={cancelDraft}
    onStartReply={(comment) => {
      replyTarget = comment;
      replyBody = '';
    }}
    onCancelReply={() => {
      replyTarget = null;
      replyBody = '';
    }}
    onPreviewReply={previewReply}
    onPreviewMerge={previewMerge}
  />
{:else if detail}
  {#if detail.moreFiles}
    <p class="notice">Showing the first 100 files. Open GitHub to see the rest.</p>
  {/if}
  {#if draftLines.length}
    <p class="notice">
      {draftLines.length} line {draftLines.length === 1 ? 'comment' : 'comments'} in your review.
      Post {draftLines.length === 1 ? 'it' : 'them'} from
      <button type="button" class="link-button" onclick={() => (page = 'summary')}>Summary</button>.
    </p>
  {/if}
  <MultiFileDiff
    bind:this={diffView}
    bind:viewed={viewedFiles}
    files={changedFiles}
    mode={diffMode}
    onOpenLine={target ? openFile : undefined}
    onLoadFullText={(path) => void loadFullText(path)}
    onLineComment={detail.state === 'OPEN' ? startLineDraft : undefined}
    fileFooter={lineDrafts}
  />
{:else if detailLoading}
  <p class="notice"><WorkingSpinner size={12} /> Loading pull request…</p>
{/if}

<PullRequestConfirmDialogs
  selectedRepository={pr.repository}
  selectedNumber={pr.number}
  hasDraftComment={Boolean(draftSummary.trim() || draftLines.length)}
  {pendingReview}
  {pendingComment}
  {pendingReply}
  {pendingMerge}
  onCancelReview={() => (pendingReview = null)}
  onConfirmReview={confirmReview}
  onCancelComment={() => (pendingComment = null)}
  onConfirmComment={confirmComment}
  onCancelReply={() => (pendingReply = null)}
  onConfirmReply={confirmReply}
  onCancelMerge={() => (pendingMerge = null)}
  onConfirmMerge={confirmMerge}
/>

<style>
  .notice { font-size: var(--text-quiet); color: var(--color-text-3); margin: var(--space-2) var(--space-4); }
  .notice.error { color: var(--color-bad); }
  .link-button { border: 0; padding: 0; background: none; color: var(--color-live); font: inherit; cursor: pointer; text-decoration: underline; }
</style>
