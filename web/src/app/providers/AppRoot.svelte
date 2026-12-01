<script lang="ts">
  import '../styles/assemblyTheme.css';
  import { untrack, type Snippet } from 'svelte';
  import { machineDirectoryStore } from '@/entities/machine';
  import { projectDirectoryStore } from '@/entities/project';
  import { providerDirectoryStore } from '@/entities/provider';
  import {
    sessionDirectoryStore,
    sessionInspectedTargetStore,
    sessionSelectionStore
  } from '@/entities/session';
  import { socketConnectionStore } from '@/shared/api';
  import { appSettingsStore, preferencesStore } from '@/shared/config';
  import { backendClockStore } from '@/shared/lib';
  import {
    createNativeChatSlotBridge,
    setNativeChatSlotBridge,
    subscribeHybridHostEvents,
    type HybridHostEvent
  } from '@/shared/native-host';
  import {
    workbenchNavigationStore,
    workbenchSignalsStore,
    workbenchTargetSessionField,
    type WorkbenchTarget
  } from '@/shared/routing';
  import { applyAppFontSize, applyMonoFont, applyTheme, applyUiFont } from '@/shared/theme';
  import * as Tooltip from '@/shared/ui/tooltip';

  let { children }: { children: Snippet } = $props();

  const nativeBridge = createNativeChatSlotBridge();
  setNativeChatSlotBridge(nativeBridge);

  function decodeHexUtf8(hex: string): string | null {
    if (hex.length % 2 !== 0 || !/^[0-9a-f]+$/i.test(hex)) return null;
    const bytes = new Uint8Array(hex.length / 2);
    for (let i = 0; i < bytes.length; i += 1) {
      bytes[i] = Number.parseInt(hex.slice(i * 2, i * 2 + 2), 16);
    }
    return new TextDecoder().decode(bytes);
  }

  function resolveHostFileTarget(args: {
    sessionId: string | null;
    machine: string | null;
    checkoutRoot: string | null;
    folderViewId?: string | null;
  }): WorkbenchTarget | null {
    const inspected = sessionInspectedTargetStore.target;
    if (args.folderViewId) {
      if (inspected && workbenchTargetSessionField(inspected) === args.folderViewId) {
        return inspected;
      }
      const parts = args.folderViewId.split(':');
      if (parts.length === 3 && parts[0] === 'view') {
        const projectId = decodeHexUtf8(parts[1]);
        const folder = decodeHexUtf8(parts[2]);
        if (projectId && folder) {
          return {
            kind: 'folder-view',
            machine: args.machine || 'local',
            projectId,
            folder
          };
        }
      }
      return inspected;
    }
    if (args.sessionId) {
      if (inspected?.kind === 'session' && inspected.sessionId === args.sessionId) {
        return inspected;
      }
      const selected = sessionSelectionStore.selected;
      return {
        kind: 'session',
        machine: args.machine || selected?.machine || 'local',
        sessionId: args.sessionId,
        projectId: selected?.projectId ?? null,
        checkoutRoot: args.checkoutRoot ?? selected?.checkoutRoot ?? selected?.root ?? null
      };
    }
    return inspected;
  }

  function handleHybridHostEvent(event: HybridHostEvent): void {
    sessionSelectionStore.syncFromNative(event);
    if (event.type === 'openFile') {
      const target = resolveHostFileTarget(event);
      workbenchNavigationStore.openFile({ target, path: event.path });
      return;
    }
    if (event.type === 'openGitHistory') {
      const target = resolveHostFileTarget(event);
      const label = event.path.split('/').pop() || event.path;
      workbenchNavigationStore.openSecondaryTab('git-history', `${label} history`, {
        target,
        path: event.path
      });
      return;
    }
    if (event.type === 'filesMutated') {
      workbenchSignalsStore.bumpGitWorkingCopy();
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
      const stopProjects = projectDirectoryStore.acquire();
      const stopHostSync = subscribeHybridHostEvents(handleHybridHostEvent);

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
    applyTheme(appSettingsStore.settings.appearance.themeId);
  });

  $effect(() => {
    applyUiFont(appSettingsStore.settings.appearance.uiFontId);
    applyMonoFont(appSettingsStore.settings.appearance.monoFontId);
    applyAppFontSize(appSettingsStore.settings.appearance.appFontSize);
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
