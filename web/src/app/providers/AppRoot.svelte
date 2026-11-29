<script lang="ts">
  import '../styles/assemblyTheme.css';
  import { untrack, type Snippet } from 'svelte';
  import { machineDirectoryStore } from '@/entities/machine';
  import { projectDirectoryStore } from '@/entities/project';
  import { providerDirectoryStore } from '@/entities/provider';
  import { sessionDirectoryStore, sessionSelectionStore } from '@/entities/session';
  import { socketConnectionStore } from '@/shared/api';
  import { appSettingsStore, preferencesStore } from '@/shared/config';
  import { backendClockStore } from '@/shared/lib';
  import {
    createNativeChatSlotBridge,
    setNativeChatSlotBridge,
    subscribeHybridHostEvents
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
        sessionSelectionStore.syncFromNative(event);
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
