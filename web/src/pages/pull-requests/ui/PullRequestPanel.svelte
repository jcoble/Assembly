<script lang="ts">
  import Check from '@lucide/svelte/icons/check';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import GitBranch from '@lucide/svelte/icons/git-branch';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import Sparkles from '@lucide/svelte/icons/sparkles';
  import X from '@lucide/svelte/icons/x';
  import { onDestroy, untrack } from 'svelte';
  import {
    invalidateExpectedSourceIfStale,
    resolveExpectedSourceForTarget,
    type GitWorkingStatus
  } from '@/entities/git-repository';
  import { GitHubSignInCard, isGitHubNotSignedInError } from '@/features/github-auth';
  import {
    fetchGitBranches,
    fetchGitStatus,
    fetchPullRequestDetail,
    isSocketAbort,
    launchGitOperation,
    type GitOperationHandle,
    type PullRequestCreatedDto,
    type PullRequestDraftDto
  } from '@/shared/api';
  import { cn, createAbortScope } from '@/shared/lib';
  import {
    workbenchTargetKey,
    workbenchTargetSessionField,
    type WorkbenchTarget
  } from '@/shared/routing';
  import { buttonVariants } from '@/shared/ui/button';
  import * as DropdownMenu from '@/shared/ui/dropdown-menu';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    beginPullRequestGeneration,
    beginPullRequestPush,
    canCreatePullRequest,
    createPullRequestFlowModel,
    failPullRequest,
    finishPullRequestCreation,
    finishPullRequestGeneration,
    pullRequestActionLabel,
    setPullRequestChecks,
    setPullRequestContext,
    type PullRequestFlowModel
  } from '../model/prFlow';
  import { prCheckTone, summarizeChecks } from '../model/pullRequestFormat';

  interface Props {
    target: WorkbenchTarget | null;
    status?: GitWorkingStatus | null;
    canWrite?: boolean;
    onClose?: () => void;
    onCreated?: (created: { number: number; url: string }) => void;
  }

  let { target, status = null, canWrite = true, onClose, onCreated }: Props = $props();

  let model = $state<PullRequestFlowModel>(createPullRequestFlowModel());
  let baseChoices = $state<string[]>([]);
  let baseMenuOpen = $state(false);
  let baseMenuChoices = $state<string[]>([]);
  let baseMenuValue = $state('');
  let checkoutRoot = $state<string | null>(null);
  let disposed = false;
  const reads = createAbortScope();
  let activeOp: GitOperationHandle | null = null;

  const busy = $derived(model.state === 'generating' || model.state === 'pushing');
  const canCreate = $derived(canCreatePullRequest(model, canWrite));

  function targetCheckoutRoot(active: WorkbenchTarget | null): string | null {
    if (!active) return null;
    return active.kind === 'session' ? (active.checkoutRoot ?? null) : active.folder;
  }

  function expectedCheckoutRoot(): string | undefined {
    return checkoutRoot ?? status?.checkoutRoot ?? targetCheckoutRoot(target) ?? undefined;
  }

  let initializedTargetKey: string | null = null;

  $effect(() => {
    const nextKey = target ? workbenchTargetKey(target) : '';
    untrack(() => {
      if (initializedTargetKey === nextKey) return;
      initializedTargetKey = nextKey;
      activeOp?.dispose();
      activeOp = null;
      model = createPullRequestFlowModel();
      baseChoices = [];
      baseMenuOpen = false;
      checkoutRoot = targetCheckoutRoot(target);
      void initialize();
    });
  });

  onDestroy(() => {
    disposed = true;
    reads.dispose();
    activeOp?.dispose();
    activeOp = null;
  });

  function sessionField(): string | null {
    return target ? workbenchTargetSessionField(target) : null;
  }

  async function initialize(): Promise<void> {
    const session = sessionField();
    if (!target || !session) {
      model = failPullRequest(model, 'No repository is selected.');
      return;
    }
    const activeTarget = target;
    const signal = reads.next();
    try {
      const expectedSource = await resolveExpectedSourceForTarget(activeTarget, signal);
      if (disposed || signal.aborted) return;
      const [statusDto, branchList] = await Promise.all([
        fetchGitStatus(session, { signal, expectedSource }),
        fetchGitBranches(session, { signal, expectedSource })
      ]);
      if (disposed || signal.aborted) return;
      checkoutRoot =
        statusDto.checkoutRoot ?? status?.checkoutRoot ?? targetCheckoutRoot(activeTarget);
      const branch = statusDto.branch ?? status?.branch ?? '';
      const base = branchList.defaultBranch || 'main';
      const names = (branchList.branches ?? []).map((b) => b.name);
      baseChoices = names.includes(base) ? names : [base, ...names];
      model = setPullRequestContext(model, { branch, base });
      model = { ...model, state: 'ready' };
    } catch (error) {
      invalidateExpectedSourceIfStale(error, activeTarget.machine);
      if (!disposed && !signal.aborted && !isSocketAbort(error)) {
        model = failPullRequest(model, error);
      }
    }
  }

  async function generateDetails(): Promise<void> {
    const session = sessionField();
    if (!target || !session || busy) return;
    const activeTarget = target;
    activeOp?.dispose();
    model = beginPullRequestGeneration(model);
    try {
      const expectedSource = await resolveExpectedSourceForTarget(activeTarget);
      if (disposed) return;
      activeOp = launchGitOperation({
        action: 'draftPr',
        session,
        expectedSource,
        expectedCheckoutRoot: expectedCheckoutRoot(),
        args: { base: model.base },
        onComplete(opStatus) {
          activeOp = null;
          if (disposed) return;
          if (opStatus.state === 'succeeded') {
            const drafted = (opStatus.result ?? {}) as Partial<PullRequestDraftDto>;
            model = finishPullRequestGeneration(model, {
              title: drafted.title ?? '',
              description: drafted.description ?? ''
            });
          } else {
            invalidateExpectedSourceIfStale(opStatus.error, activeTarget.machine);
            model = failPullRequest(model, opStatus.error || 'Could not draft pull request details.');
          }
        },
        onTransportError(message) {
          activeOp = null;
          invalidateExpectedSourceIfStale(message, activeTarget.machine);
          if (!disposed) model = failPullRequest(model, message);
        }
      });
    } catch (error) {
      invalidateExpectedSourceIfStale(error, activeTarget.machine);
      if (!disposed) model = failPullRequest(model, error);
    }
  }

  async function createPullRequest(): Promise<void> {
    const session = sessionField();
    if (!target || !session || !canCreate || busy) return;
    const activeTarget = target;
    activeOp?.dispose();
    model = beginPullRequestPush(model);
    try {
      const expectedSource = await resolveExpectedSourceForTarget(activeTarget);
      if (disposed) return;
      activeOp = launchGitOperation({
        action: 'createPr',
        session,
        expectedSource,
        expectedCheckoutRoot: expectedCheckoutRoot(),
        args: {
          base: model.base,
          title: model.title.trim(),
          description: model.description.trim(),
          draft: model.draft
        },
        onComplete(opStatus) {
          activeOp = null;
          if (disposed) return;
          if (opStatus.state === 'succeeded') {
            const created = (opStatus.result ?? {}) as Partial<PullRequestCreatedDto>;
            if (typeof created.number === 'number') {
              model = finishPullRequestCreation(model, {
                number: created.number,
                url: created.url ?? ''
              });
              onCreated?.({ number: created.number, url: created.url ?? '' });
              void pollStatus();
            } else {
              model = failPullRequest(model, 'Pull request created without a number.');
            }
          } else {
            invalidateExpectedSourceIfStale(opStatus.error, activeTarget.machine);
            model = failPullRequest(model, opStatus.error || 'Could not create pull request.');
          }
        },
        onTransportError(message) {
          activeOp = null;
          invalidateExpectedSourceIfStale(message, activeTarget.machine);
          if (!disposed) model = failPullRequest(model, message);
        }
      });
    } catch (error) {
      invalidateExpectedSourceIfStale(error, activeTarget.machine);
      if (!disposed) model = failPullRequest(model, error);
    }
  }

  async function pollStatus(): Promise<void> {
    const session = sessionField();
    if (disposed || !target || !session || model.number === null) return;
    const activeTarget = target;
    const signal = reads.next();
    try {
      const expectedSource = await resolveExpectedSourceForTarget(activeTarget, signal);
      if (disposed || signal.aborted) return;
      const detail = await fetchPullRequestDetail(
        { session, number: model.number, expectedSource },
        { signal }
      );
      if (disposed || signal.aborted) return;
      const checks = detail.checks ?? [];
      const failing = checks.some((c) => prCheckTone(c) === 'bad');
      const pending = checks.some((c) => prCheckTone(c) === 'attention');
      const checkState =
        checks.length === 0 ? 'none' : failing ? 'failing' : pending ? 'pending' : 'passing';
      model = setPullRequestChecks(model, {
        number: detail.number,
        url: detail.url,
        state: detail.state,
        checks: checkState,
        checkSummary: summarizeChecks(checks)
      });
    } catch (error) {
      invalidateExpectedSourceIfStale(error, activeTarget.machine);
      if (!disposed && !signal.aborted && !isSocketAbort(error)) {
        model = { ...model, error: error instanceof Error ? error.message : String(error) };
      }
    }
  }

  function snapshotBaseMenu(open: boolean): void {
    baseMenuOpen = open;
    if (!open) return;
    baseMenuValue = model.base;
    baseMenuChoices = baseChoices.length > 0 ? [...baseChoices] : [model.base];
  }

  const panelButton =
    'inline-flex items-center justify-center gap-1.5 rounded-[7px] px-2.5 py-1.5 text-[12px] ' +
    'border-0 font-medium transition-colors focus-visible:ring-3 focus-visible:ring-ring/50 outline-none ' +
    'disabled:pointer-events-none disabled:opacity-50';
</script>

{#if baseMenuOpen}
  <DropdownMenu.Portal>
    <div
      class="dismiss-backdrop z-[249]"
      data-occludes-chat
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        baseMenuOpen = false;
      }}
    ></div>
  </DropdownMenu.Portal>
{/if}

<section
  class="flex max-h-[min(620px,72vh)] min-h-0 shrink-0 flex-col border-b border-[var(--color-border)] bg-[var(--color-surface)]"
  data-testid="pr-panel"
  aria-label="New pull request"
>
  <header class="flex shrink-0 items-center gap-2 border-b border-[var(--color-border)]/70 px-3 py-2">
    <GitBranch class="size-4 shrink-0 text-[var(--color-accent)]" aria-hidden="true" />
    <div class="min-w-0 flex-1">
      <h2 class="truncate text-[14px] font-semibold">New pull request</h2>
      <p class="truncate text-[12px] text-[var(--color-text-2)]">
        Draft with the utility model or write the handoff yourself.
      </p>
    </div>
    <button
      type="button"
      class={buttonVariants({ variant: 'ghost', size: 'icon-xs' })}
      aria-label="Close new pull request"
      title="Close new pull request"
      onclick={() => onClose?.()}
    >
      <X class="size-3.5" aria-hidden="true" />
    </button>
  </header>

  <div class="min-h-0 overflow-y-auto px-3 py-2.5">
    <div class="flex items-center gap-2 text-[12px]" data-testid="pr-branch-base-row">
      <span
        class="min-w-0 flex-1 truncate rounded-[7px] bg-[var(--color-bg)] px-2.5 py-2 font-mono text-[var(--color-text)]"
        title={model.branch}
      >
        {model.branch || status?.branch || 'current branch'}
      </span>
      <span class="shrink-0 text-[var(--color-text-3)]" aria-hidden="true">→</span>
      <DropdownMenu.Root open={baseMenuOpen} onOpenChange={snapshotBaseMenu}>
        <DropdownMenu.Trigger
          class="min-w-0 flex-1 truncate rounded-[7px] bg-[var(--color-bg)] px-2.5 py-2 text-left font-mono text-[13px] text-[var(--color-text)] outline-none focus-visible:ring-3 focus-visible:ring-ring/50 disabled:opacity-60"
          disabled={busy || model.state === 'created'}
          aria-label="Base branch"
          title="Which branch this pull request merges into"
          data-testid="pr-base-select"
        >
          {model.base}
        </DropdownMenu.Trigger>
        <DropdownMenu.Content class="max-h-[240px] w-[240px] overflow-y-auto" align="end">
          {#each baseMenuChoices.length > 0 ? baseMenuChoices : [baseMenuValue] as choice (choice)}
            <DropdownMenu.Item onSelect={() => (model.base = choice)}>
              <span class="min-w-0 truncate font-mono">{choice}</span>
            </DropdownMenu.Item>
          {/each}
        </DropdownMenu.Content>
      </DropdownMenu.Root>
    </div>

    {#if model.state === 'generating'}
      <div
        class="mt-2 flex items-center gap-2 rounded-[7px] bg-[var(--color-elevated)] px-2.5 py-2 text-[12px] text-[var(--color-text-2)]"
        data-testid="pr-generating-state"
        aria-live="polite"
      >
        <WorkingSpinner size={14} />
        <span>Generating title &amp; description...</span>
      </div>
    {/if}

    <div class="mt-2 flex flex-col gap-2">
      <label class="block">
        <span class="mb-1 block text-[11px] font-medium uppercase tracking-[0.08em] text-[var(--color-text-3)]">
          Title
        </span>
        <input
          class="w-full rounded-[7px] border border-transparent bg-[var(--color-bg)] px-2.5 py-2 text-[13px] text-[var(--color-text)] outline-none placeholder:text-[var(--color-text-3)] focus-visible:border-(color:--focus-border) disabled:opacity-60"
          bind:value={model.title}
          placeholder="Pull request title"
          disabled={busy || model.state === 'created'}
          data-testid="pr-title-input"
        />
      </label>
      <label class="block">
        <span class="mb-1 block text-[11px] font-medium uppercase tracking-[0.08em] text-[var(--color-text-3)]">
          Description
        </span>
        <textarea
          class="min-h-[104px] w-full resize-y rounded-[7px] border border-transparent bg-[var(--color-bg)] px-2.5 py-2 text-[13px] leading-[18px] text-[var(--color-text)] outline-none placeholder:text-[var(--color-text-3)] focus-visible:border-(color:--focus-border) disabled:opacity-60"
          bind:value={model.description}
          placeholder="What changed and how it was checked"
          disabled={busy || model.state === 'created'}
          data-testid="pr-description-input"
        ></textarea>
      </label>
    </div>

    <label class="mt-2 flex items-center gap-2 rounded-[7px] bg-[var(--color-bg)] px-2.5 py-2 text-[12px] text-[var(--color-text-2)]">
      <input
        type="checkbox"
        bind:checked={model.draft}
        disabled={busy || model.state === 'created'}
        data-testid="pr-draft-checkbox"
      />
      <span>Create as draft</span>
    </label>

    {#if model.state !== 'created'}
      <div class="mt-2 flex gap-2">
        <button
          type="button"
          class={cn(
            panelButton,
            'bg-[var(--color-elevated)] text-[var(--color-text-2)] hover:bg-[var(--color-hover)] hover:text-[var(--color-text)]'
          )}
          disabled={busy || !target}
          title="Draft the title and description from this branch's diff"
          onclick={() => void generateDetails()}
          data-testid="pr-regenerate"
        >
          <Sparkles class="size-3.5" aria-hidden="true" />
          Draft with AI
        </button>
        <button
          type="button"
          class={cn(
            panelButton,
            'flex-1 bg-[var(--color-accent)] text-[var(--color-on-accent)] hover:brightness-110'
          )}
          disabled={!canCreate || busy}
          title={canCreate ? 'Push this branch and create the pull request' : 'Enter a title first'}
          onclick={() => void createPullRequest()}
          data-testid="pr-create"
        >
          {#if busy}<WorkingSpinner size={14} />{/if}
          {pullRequestActionLabel(model)}
        </button>
      </div>
    {:else}
      <div
        class="mt-2 flex items-center gap-2 rounded-[7px] bg-[var(--color-live-bg)] px-2.5 py-2 text-[12px]"
        data-testid="pr-status-card"
      >
        <Check class="size-3.5 shrink-0 text-[var(--color-good)]" aria-hidden="true" />
        <div class="min-w-0 flex-1">
          <p class="font-medium text-[var(--color-text)]">PR #{model.number ?? '—'} created</p>
          <p class="truncate text-[var(--color-text-2)]">
            {model.checkSummary || 'Checking status…'}
          </p>
        </div>
        {#if model.url}
          <a
            class={buttonVariants({ variant: 'ghost', size: 'icon-xs' })}
            href={model.url}
            target="_blank"
            rel="noreferrer"
            aria-label="Open pull request"
            title={model.url}
          >
            <ExternalLink class="size-3.5" aria-hidden="true" />
          </a>
        {/if}
        <button
          type="button"
          class={buttonVariants({ variant: 'ghost', size: 'icon-xs' })}
          onclick={() => void pollStatus()}
          title="Refresh pull request checks"
          aria-label="Refresh pull request checks"
        >
          <RefreshCw class="size-3.5" aria-hidden="true" />
        </button>
      </div>
    {/if}

    {#if model.error}
      {#if isGitHubNotSignedInError(model.error)}
        <GitHubSignInCard compact />
      {:else}
        <p
          class="mt-2 rounded-[7px] bg-[var(--color-bad-bg)] px-2.5 py-2 text-[12px] leading-[16px] text-[var(--color-bad)]"
          role="alert"
          data-testid="pr-error"
        >
          {model.error}
        </p>
      {/if}
    {/if}
  </div>
</section>
