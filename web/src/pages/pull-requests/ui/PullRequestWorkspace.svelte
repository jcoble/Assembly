<script lang="ts">
  import { onDestroy, untrack } from 'svelte';
  import {
    clearExpectedSourceCache,
    invalidateExpectedSourceIfStale,
    resolveExpectedSourceForTarget
  } from '@/entities/git-repository';
  import { projectDirectoryStore } from '@/entities/project';
  import {
    backendGap,
    engineStreamStore,
    fetchPullRequests,
    isSocketAbort,
    socketConnectionStore,
    type PullRequestSummaryDto
  } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import {
    workbenchTargetKey,
    workbenchTargetSessionField,
    type WorkbenchTarget
  } from '@/shared/routing';
  import type { PullRequestOwnerProject } from '../model/pullRequestActions';
  import {
    dotnetPullRequestState,
    githubRepositorySlug,
    type PullRequestScope,
    type PullRequestState
  } from '../model/pullRequestSearch';
  import { pullRequestSelection } from '../model/pullRequestSelection.svelte';
  import PullRequestDetailView from './PullRequestDetailView.svelte';
  import PullRequestListView from './PullRequestListView.svelte';

  interface Props {
    showing?: boolean;
    target?: WorkbenchTarget | null;
    initialPrNumber?: number | null;
  }
  let { showing = true, target = null, initialPrNumber = null }: Props = $props();

  let stateFilter = $state<PullRequestState>('open');
  let scope = $state<PullRequestScope>('everyone');
  let projectFilter = $state('');
  let searchInput = $state('');
  let searchedText = '';
  let items = $state<PullRequestSummaryDto[]>([]);
  let cursor = $state<string | null>(null);
  let totalCount = $state(0);
  let loading = $state(false);
  let loaded = $state(false);
  let error = $state<string | null>(null);
  let generation = 0;

  const listScope = createAbortScope();
  onDestroy(() => listScope.dispose());

  const githubProjects = $derived(
    projectDirectoryStore.list
      .map((project) => ({ project, slug: githubRepositorySlug(project.repoKey) }))
      .filter((entry): entry is { project: (typeof projectDirectoryStore.list)[number]; slug: string } =>
        Boolean(entry.slug)
      )
  );
  const projectOptions = $derived(
    githubProjects.map((entry) => ({ id: entry.project.id, title: entry.project.title }))
  );
  const projectLabel = $derived(
    githubProjects.find((entry) => entry.project.id === projectFilter)?.project.title ??
      'All projects'
  );

  function resolveProject(repository: string): PullRequestOwnerProject | null {
    const match = githubProjects.find(
      (entry) => entry.slug.toLowerCase() === repository.toLowerCase()
    );
    if (match) {
      return {
        id: match.project.id,
        machine: match.project.machine,
        rootPath: match.project.rootPath
      };
    }
    if (target?.projectId) {
      const byTarget = projectDirectoryStore.getById(target.projectId);
      if (byTarget && githubRepositorySlug(byTarget.repoKey)?.toLowerCase() === repository.toLowerCase()) {
        return { id: byTarget.id, machine: byTarget.machine, rootPath: byTarget.rootPath };
      }
    }
    return null;
  }

  function sessionField(): string | null {
    return target ? workbenchTargetSessionField(target) : null;
  }

  async function load(reset: boolean): Promise<void> {
    const current = ++generation;
    const signal = listScope.next();
    loading = true;
    error = null;
    try {
      const wireState = dotnetPullRequestState(stateFilter, scope);
      if (!wireState) {
        backendGap(
          'git',
          `prs:state=${stateFilter}`,
          'mac-command-bar/src/lib/shell/git/github/PullRequestWorkspace.svelte'
        );
      }
      if (reset) searchedText = searchInput.trim();
      const chosenProject = githubProjects.find((entry) => entry.project.id === projectFilter);
      const repositories = chosenProject
        ? [chosenProject.slug]
        : githubProjects.length > 0
          ? githubProjects.map((entry) => entry.slug)
          : null;
      const expectedSource = repositories
        ? null
        : await resolveExpectedSourceForTarget(target, signal);
      if (current !== generation || signal.aborted) return;
      const result = await fetchPullRequests(
        {
          session: repositories ? null : sessionField(),
          repositories,
          state: wireState,
          search: searchedText || null,
          cursor: reset ? null : cursor,
          expectedSource
        },
        { signal, key: 'git:prs' }
      );
      if (current !== generation || signal.aborted) return;
      items = reset ? (result.items ?? []) : [...items, ...(result.items ?? [])];
      cursor = result.cursor ?? null;
      totalCount = result.total ?? items.length;
      loaded = true;
    } catch (reason) {
      invalidateExpectedSourceIfStale(reason, target?.machine);
      if (current !== generation || signal.aborted || isSocketAbort(reason)) return;
      error = reason instanceof Error ? reason.message : String(reason);
      if (reset) {
        items = [];
        cursor = null;
      }
    } finally {
      if (current === generation) loading = false;
    }
  }

  function onSearchKey(event: KeyboardEvent): void {
    if (event.key !== 'Enter') return;
    void load(true);
  }

  function onSearchInput(): void {
    if (searchInput.trim() === '' && searchedText !== '') void load(true);
  }

  $effect(() => {
    const machine = socketConnectionStore.localEngineMachine;
    if (!showing || !machine) return;
    return untrack(() => engineStreamStore.watchScope({ machine, topic: 'prs', key: null }));
  });

  let lastLoadKey = '';
  const loadContextKey = $derived(
    `${target ? workbenchTargetKey(target) : ''}\u0000${githubProjects.map((entry) => entry.slug).join(',')}`
  );

  $effect(() => {
    if (!showing) {
      untrack(() => listScope.next());
      return;
    }
    const nextKey = loadContextKey;
    untrack(() => {
      if (nextKey === lastLoadKey && (loaded || loading || error)) return;
      lastLoadKey = nextKey;
      void load(true);
    });
  });

  $effect(() => {
    if (!initialPrNumber || items.length === 0) return;
    const found = items.find((item) => item.number === initialPrNumber);
    if (found) untrack(() => (pullRequestSelection.selected = found));
  });
</script>

<div class="workspace" data-selectable="true">
  {#if pullRequestSelection.selected}
    <PullRequestDetailView
      pr={pullRequestSelection.selected}
      {target}
      {resolveProject}
      onBack={() => (pullRequestSelection.selected = null)}
      onMerged={(repository, number) => {
        items = items.filter((item) => item.repository !== repository || item.number !== number);
      }}
    />
  {:else}
    <PullRequestListView
      {target}
      {items}
      {cursor}
      {totalCount}
      {loading}
      {loaded}
      {error}
      bind:searchInput
      {stateFilter}
      {scope}
      {projectFilter}
      {projectLabel}
      {projectOptions}
      {onSearchKey}
      {onSearchInput}
      onStateChange={(next) => {
        stateFilter = next;
        void load(true);
      }}
      onScopeChange={(next) => {
        scope = next;
        void load(true);
      }}
      onProjectChange={(next) => {
        projectFilter = next;
        void load(true);
      }}
      onRefresh={() => {
        clearExpectedSourceCache(target?.machine);
        void load(true);
      }}
      onLoadMore={() => void load(false)}
      onSelect={(item) => (pullRequestSelection.selected = item)}
    />
  {/if}
</div>

<style>
  .workspace {
    container-type: inline-size;
    display: flex;
    flex-direction: column;
    height: 100%;
    min-height: 0;
    min-width: 0;
    background: var(--color-bg);
    color: var(--color-text);
  }
</style>
