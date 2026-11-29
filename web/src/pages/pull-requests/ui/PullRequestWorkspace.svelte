<script lang="ts">
  import { onDestroy, untrack } from 'svelte';
  import {
    clearExpectedSourceCache,
    invalidateExpectedSourceIfStale,
    resolveExpectedSourceForTarget
  } from '@/entities/git-repository';
  import { projectDirectoryStore } from '@/entities/project';
  import {
    engineStreamStore,
    fetchPullRequests,
    isSocketAbort,
    socketConnectionStore,
    type PullRequestSummaryDto
  } from '@/shared/api';
  import { createAbortScope } from '@/shared/lib';
  import {
    folderViewId,
    workbenchTargetKey,
    workbenchTargetSessionField,
    type WorkbenchTarget
  } from '@/shared/routing';
  import type { PullRequestOwnerProject } from '../model/pullRequestActions';
  import {
    ACTIVE_REMOTE_TARGET_FILTER,
    dotnetPullRequestQuery,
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

  let stateFilter = $state<PullRequestState>('all');
  let scope = $state<PullRequestScope>('everyone');
  let projectFilter = $state('');
  let followedTargetKey: string | null = null;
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
  const localGithubProjects = $derived(
    githubProjects.filter((entry) => entry.project.machine === 'local')
  );
  const remoteGithubProjects = $derived(
    githubProjects.filter((entry) => entry.project.machine !== 'local')
  );
  const activeRemoteOption = $derived.by(() => {
    if (!target || target.machine === 'local') return null;
    const matched = remoteGithubProjects.find(
      (entry) => entry.project.id === target.projectId && entry.project.machine === target.machine
    );
    if (matched) return null;
    const rawPath = target.kind === 'session' ? target.checkoutRoot : target.folder;
    const label = rawPath?.split('/').filter(Boolean).at(-1) || 'Active workspace';
    return { id: ACTIVE_REMOTE_TARGET_FILTER, title: `${label} (${target.machine})` };
  });
  const projectOptions = $derived([
    ...localGithubProjects.map((entry) => ({ id: entry.project.id, title: entry.project.title })),
    ...remoteGithubProjects.map((entry) => ({
      id: entry.project.id,
      title: `${entry.project.title} (${entry.project.machine})`
    })),
    ...(activeRemoteOption ? [activeRemoteOption] : [])
  ]);
  const projectLabel = $derived(
    projectOptions.find((option) => option.id === projectFilter)?.title ?? 'All local projects'
  );

  function defaultProjectFilterFor(active: WorkbenchTarget | null): string {
    if (!active) return '';
    if (active.projectId) {
      const exact = githubProjects.find(
        (entry) => entry.project.id === active.projectId && entry.project.machine === active.machine
      );
      if (exact) return exact.project.id;
    }
    if (active.machine !== 'local') return ACTIVE_REMOTE_TARGET_FILTER;
    return '';
  }

  function resolveProject(repository: string): PullRequestOwnerProject | null {
    if (projectFilter === ACTIVE_REMOTE_TARGET_FILTER) return null;
    const lower = repository.toLowerCase();
    const chosen = githubProjects.find((entry) => entry.project.id === projectFilter);
    if (chosen && chosen.slug.toLowerCase() === lower) {
      return {
        id: chosen.project.id,
        machine: chosen.project.machine,
        rootPath: chosen.project.rootPath
      };
    }
    if (target?.projectId) {
      const byTarget = projectDirectoryStore.getById(target.projectId);
      if (
        byTarget &&
        byTarget.machine === target.machine &&
        githubRepositorySlug(byTarget.repoKey)?.toLowerCase() === lower
      ) {
        return { id: byTarget.id, machine: byTarget.machine, rootPath: byTarget.rootPath };
      }
    }
    const localMatch = localGithubProjects.find((entry) => entry.slug.toLowerCase() === lower);
    if (localMatch) {
      return {
        id: localMatch.project.id,
        machine: localMatch.project.machine,
        rootPath: localMatch.project.rootPath
      };
    }
    const anyMatch = githubProjects.find((entry) => entry.slug.toLowerCase() === lower);
    if (anyMatch) {
      return {
        id: anyMatch.project.id,
        machine: anyMatch.project.machine,
        rootPath: anyMatch.project.rootPath
      };
    }
    return null;
  }

  async function load(reset: boolean): Promise<void> {
    const current = ++generation;
    const signal = listScope.next();
    loading = true;
    error = null;
    let routeMachine = target?.machine ?? null;
    try {
      if (reset) searchedText = searchInput.trim();
      const wireQuery = dotnetPullRequestQuery(stateFilter, scope, searchedText);
      const chosenProject = githubProjects.find((entry) => entry.project.id === projectFilter);

      let session: string | null = null;
      let repositories: string[] | null = null;
      let expectedSource = null;

      if (projectFilter === ACTIVE_REMOTE_TARGET_FILTER && target) {
        routeMachine = target.machine;
        session = workbenchTargetSessionField(target);
        expectedSource = await resolveExpectedSourceForTarget(target, signal);
      } else if (chosenProject) {
        routeMachine = chosenProject.project.machine;
        if (chosenProject.project.machine !== 'local') {
          if (
            target?.kind === 'session' &&
            target.machine === chosenProject.project.machine &&
            target.projectId === chosenProject.project.id
          ) {
            session = workbenchTargetSessionField(target);
            expectedSource = await resolveExpectedSourceForTarget(target, signal);
          } else {
            session = folderViewId(chosenProject.project.id, chosenProject.project.rootPath);
          }
        } else {
          repositories = [chosenProject.slug];
        }
      } else if (localGithubProjects.length > 0) {
        routeMachine = 'local';
        repositories = localGithubProjects.map((entry) => entry.slug);
      } else if (target) {
        routeMachine = target.machine;
        session = workbenchTargetSessionField(target);
        expectedSource = await resolveExpectedSourceForTarget(target, signal);
      } else {
        items = [];
        cursor = null;
        totalCount = 0;
        loaded = true;
        error = 'No selected project has a GitHub origin remote.';
        return;
      }

      if (current !== generation || signal.aborted) return;
      const result = await fetchPullRequests(
        {
          session,
          repositories,
          state: wireQuery.state,
          search: wireQuery.search || null,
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
      invalidateExpectedSourceIfStale(reason, routeMachine);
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
  const targetKey = $derived(target ? workbenchTargetKey(target) : '');
  const loadContextKey = $derived(
    `${targetKey}\u0000${githubProjects.map((entry) => `${entry.project.id}:${entry.project.machine}:${entry.slug}`).join(',')}`
  );

  $effect(() => {
    if (!showing) {
      untrack(() => listScope.next());
      return;
    }
    const nextTargetKey = targetKey;
    const nextKey = loadContextKey;
    untrack(() => {
      if (nextTargetKey !== followedTargetKey) {
        followedTargetKey = nextTargetKey;
        projectFilter = defaultProjectFilterFor(target);
      } else if (projectFilter && !projectOptions.some((option) => option.id === projectFilter)) {
        projectFilter = defaultProjectFilterFor(target);
      }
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
        const chosen = githubProjects.find((entry) => entry.project.id === projectFilter);
        clearExpectedSourceCache(chosen?.project.machine ?? target?.machine);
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
