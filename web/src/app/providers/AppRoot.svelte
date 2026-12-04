<script lang="ts">
  import '../styles/assemblyTheme.css';
  import { untrack, type Snippet } from 'svelte';
  import { machineDirectoryStore } from '@/entities/machine';
  import { projectDirectoryStore, projectSetupRequestStore } from '@/entities/project';
  import { providerDirectoryStore, providerOpsStore } from '@/entities/provider';
  import {
    sessionDirectoryStore,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import { providerSignInModalStore, usProxyPromptModalStore } from '@/features/provider-auth';
  import { githubRepositorySlug } from '@/pages/pull-requests';
  import { socketConnectionStore } from '@/shared/api';
  import { appSettingsStore, preferencesStore } from '@/shared/config';
  import { backendClockStore } from '@/shared/lib';
  import {
    createNativeChatSlotBridge,
    setNativeChatSlotBridge,
    subscribeHybridHostEvents,
    syncNativeAppearance,
    type HybridHostEvent
  } from '@/shared/native-host';
  import {
    workbenchNavigationStore,
    workbenchSignalsStore
  } from '@/shared/routing';
  import { applyAppFontSize, applyMonoFont, applyTheme, applyUiFont } from '@/shared/theme';
  import * as Tooltip from '@/shared/ui/tooltip';
  import { resolveHostFileTarget } from './resolveHostFileTarget';

  let { children }: { children: Snippet } = $props();

  const nativeBridge = createNativeChatSlotBridge();
  setNativeChatSlotBridge(nativeBridge);

  function handleHybridHostEvent(event: HybridHostEvent): void {
    if (event.type === 'openProviderSignIn') {
      const matchedAgent = Object.values(providerDirectoryStore.agentsByMachine)
        .flat()
        .find((agent) => agent.id === event.provider);
      providerSignInModalStore.open({
        machine: event.machine,
        machineLabel: event.machineLabel,
        provider: event.provider,
        providerName: event.providerName,
        providerTargetId: event.providerTargetId,
        accountContext: event.accountContext,
        icon: matchedAgent?.icon ?? null
      });
      return;
    }
    if (event.type === 'openNeed') {
      workbenchNavigationStore.openFullFrame('build-board');
      return;
    }
    if (event.type === 'openSettings') {
      workbenchNavigationStore.openFullFrame('settings', event.section);
      return;
    }
    if (event.type === 'chatFocused') {
      workbenchSignalsStore.bumpChatFocused();
      return;
    }
    if (event.type === 'openProviderProxyPrompt') {
      const matchedAgent = Object.values(providerDirectoryStore.agentsByMachine)
        .flat()
        .find((agent) => agent.id === event.provider);
      const machineId = event.machine ?? socketConnectionStore.localEngineMachine ?? 'local';
      usProxyPromptModalStore.open({
        sessionId: event.sessionId,
        machine: machineId,
        machineLabel: event.machineLabel,
        isRemote: event.isRemote,
        provider: event.provider,
        providerName: matchedAgent?.name ?? event.provider,
        icon: matchedAgent?.icon ?? null
      });
      return;
    }
    if (event.type === 'openNewProject') {
      projectSetupRequestStore.openSetup({
        source: event.source,
        machine: event.machine
      });
      return;
    }
    if (event.type === 'openProviderSettings') {
      workbenchNavigationStore.openFullFrame('settings', 'plugins');
      return;
    }
    sessionSelectionStore.syncFromNative(event);
    if (event.type === 'openFile') {
      const target = resolveHostFileTarget(
        event,
        sessionInspectedTargetStore.target,
        sessionSelectionStore.selected
      );
      workbenchNavigationStore.openFile({
        target,
        path: event.path,
        line: event.line ?? undefined
      });
      return;
    }
    if (event.type === 'openGitHistory') {
      const target = resolveHostFileTarget(
        event,
        sessionInspectedTargetStore.target,
        sessionSelectionStore.selected
      );
      const label = event.path.split('/').pop() || event.path;
      workbenchNavigationStore.openSecondaryTab('git-history', `${label} history`, {
        target,
        path: event.path
      });
      return;
    }
    if (event.type === 'filesMutated') {
      workbenchSignalsStore.bumpGitWorkingCopy();
      return;
    }
    if (event.type === 'openDiff') {
      const target = resolveHostFileTarget(
        {
          sessionId: event.sessionId,
          machine: event.machine,
          checkoutRoot: null
        },
        sessionInspectedTargetStore.target,
        sessionSelectionStore.selected
      );
      workbenchNavigationStore.openDiff({
        target,
        path: event.path
      });
      return;
    }
    if (event.type === 'openNotionTask') {
      if (!event.taskId && event.url) {
        workbenchNavigationStore.openBrowser(event.url);
        return;
      }
      workbenchNavigationStore.openNotionTask({
        taskId: event.taskId,
        url: event.url
      });
      return;
    }
    if (event.type === 'openBrowser') {
      workbenchNavigationStore.openBrowser(event.url);
      return;
    }
    if (event.type === 'openPullRequest') {
      const selected = sessionSelectionStore.selected;
      const activeTarget = selected
        ? {
            kind: 'session' as const,
            machine: selected.machine ?? 'local',
            sessionId: selected.id,
            projectId: selected.projectId ?? null,
            checkoutRoot: selected.checkoutRoot ?? selected.root ?? null
          }
        : null;
      const targetRepo = event.repo.trim().toLowerCase();
      const matchingProjects = projectDirectoryStore.list.filter(
        (project) => githubRepositorySlug(project.repoKey)?.toLowerCase() === targetRepo
      );
      const matchedProject =
        matchingProjects.find(
          (project) =>
            activeTarget?.projectId === project.id && activeTarget.machine === project.machine
        ) ??
        matchingProjects.find((project) => project.machine === 'local') ??
        matchingProjects[0] ??
        null;
      if (matchedProject) {
        const resolvedTarget =
          activeTarget?.projectId === matchedProject.id &&
          activeTarget.machine === matchedProject.machine
            ? activeTarget
            : {
                kind: 'folder-view' as const,
                machine: matchedProject.machine,
                projectId: matchedProject.id,
                folder: matchedProject.rootPath
              };
        workbenchNavigationStore.openPullRequest({
          target: resolvedTarget,
          number: event.number,
          repo: event.repo,
          url: event.url
        });
        return;
      }
      const activeProject = activeTarget?.projectId
        ? projectDirectoryStore.list.find(
            (project) =>
              project.id === activeTarget.projectId && project.machine === activeTarget.machine
          )
        : null;
      const activeSlug = activeProject
        ? githubRepositorySlug(activeProject.repoKey)?.toLowerCase()
        : null;
      if (
        !activeTarget ||
        (activeSlug && activeSlug !== targetRepo) ||
        (projectDirectoryStore.list.length > 0 && !activeTarget.projectId)
      ) {
        workbenchNavigationStore.openBrowser(event.url);
        return;
      }
      workbenchNavigationStore.openPullRequest({
        target: activeTarget,
        number: event.number,
        repo: event.repo,
        url: event.url
      });
    }
  }

  $effect(() =>
    untrack(() => {
      const stopConn = socketConnectionStore.acquire();
      const stopClock = backendClockStore.acquire();
      const stopPrefs = preferencesStore.acquire();
      const stopSessions = sessionDirectoryStore.acquire();
      const stopAutoPick = sessionDirectoryStore.onStateLoaded((list) => {
        sessionSelectionStore.autoSelectFirstLocal(list);
      });
      const stopMachines = machineDirectoryStore.acquire();
      const stopProviderOps = providerOpsStore.acquire();
      const stopProjects = projectDirectoryStore.acquire();
      const stopHostSync = subscribeHybridHostEvents(handleHybridHostEvent);

      return () => {
        stopHostSync();
        stopProjects();
        stopProviderOps();
        stopMachines();
        stopAutoPick();
        stopSessions();
        stopPrefs();
        stopClock();
        stopConn();
        providerDirectoryStore.dispose();
        nativeBridge.dispose();
      };
    })
  );

  $effect(() => {
    const machine = socketConnectionStore.localEngineMachine;
    if (!machine) return;
    return untrack(() => {
      const stopProviders = providerDirectoryStore.watchMachine(machine);
      void providerDirectoryStore.refreshAgents('');
      return () => stopProviders();
    });
  });

  $effect(() => {
    void preferencesStore.loaded;
    void preferencesStore.values;
    untrack(() => {
      appSettingsStore.syncFromPreferences();
    });
  });

  $effect(() => {
    const theme = applyTheme(appSettingsStore.settings.appearance.themeId);
    const uiFontId = appSettingsStore.settings.appearance.uiFontId;
    const monoFontId = appSettingsStore.settings.appearance.monoFontId;
    const appFontSize = appSettingsStore.settings.appearance.appFontSize;
    applyUiFont(uiFontId);
    applyMonoFont(monoFontId);
    applyAppFontSize(appFontSize);
    syncNativeAppearance({
      themeId: theme.id,
      appFontSize,
      uiFontId,
      monoFontId,
      canvasColor: theme.tokens['--color-canvas'] ?? null
    });
  });

  $effect(() => {
    const req = workbenchNavigationStore.selectSessionRequest;
    if (!req) return;
    untrack(() => {
      sessionSelectionStore.select(req.id, req.machine ?? null, req.title ?? null);
    });
  });
</script>

<Tooltip.Provider delayDuration={0}>
  {@render children()}
</Tooltip.Provider>
