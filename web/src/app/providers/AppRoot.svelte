<script lang="ts">
  import '../styles/assemblyTheme.css';
  import { untrack, type Snippet } from 'svelte';
  import { machineDirectoryStore } from '@/entities/machine';
  import { projectDirectoryStore } from '@/entities/project';
  import { providerDirectoryStore } from '@/entities/provider';
  import { sessionDirectoryStore, sessionSelectionStore } from '@/entities/session';
  import { providerSignInModalStore } from '@/features/provider-auth';
  import { githubRepositorySlug } from '@/pages/pull-requests';
  import { socketConnectionStore } from '@/shared/api';
  import { appSettingsStore, preferencesStore } from '@/shared/config';
  import { backendClockStore } from '@/shared/lib';
  import {
    createNativeChatSlotBridge,
    setNativeChatSlotBridge,
    subscribeHybridHostEvents,
    syncNativeAppearance
  } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { applyAppFontSize, applyMonoFont, applyTheme, applyUiFont } from '@/shared/theme';
  import * as Tooltip from '@/shared/ui/tooltip';

  let { children }: { children: Snippet } = $props();

  const nativeBridge = createNativeChatSlotBridge();
  setNativeChatSlotBridge(nativeBridge);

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
      const stopProjects = projectDirectoryStore.acquire();
      const stopHostSync = subscribeHybridHostEvents((event) => {
        if (event.type === 'sessionCommitted' || event.type === 'sessionOpenFailed') {
          sessionSelectionStore.syncFromNative(event);
          return;
        }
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
        if (event.type === 'openFile') {
          const sessionId = event.sessionId || selected?.id || '';
          const target = sessionId
            ? {
                kind: 'session' as const,
                machine: event.machine ?? selected?.machine ?? 'local',
                sessionId,
                projectId: selected?.projectId ?? null,
                checkoutRoot: selected?.checkoutRoot ?? selected?.root ?? null
              }
            : activeTarget;
          workbenchNavigationStore.openFile({
            target,
            path: event.path,
            line: event.line ?? undefined
          });
          return;
        }
        if (event.type === 'openDiff') {
          const sessionId = event.sessionId || selected?.id || '';
          const target = sessionId
            ? {
                kind: 'session' as const,
                machine: event.machine ?? selected?.machine ?? 'local',
                sessionId,
                projectId: selected?.projectId ?? null,
                checkoutRoot: selected?.checkoutRoot ?? selected?.root ?? null
              }
            : activeTarget;
          workbenchNavigationStore.openDiff({
            target,
            path: event.path
          });
          return;
        }
        if (event.type === 'openNotionTask') {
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
          return;
        }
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
        }
      });

      return () => {
        stopHostSync();
        stopProjects();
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
