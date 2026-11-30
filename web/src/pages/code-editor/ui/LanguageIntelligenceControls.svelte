<script lang="ts">
  /**
   * Compact global Editor/Supercharged switch shown in the editor status bar.
   * Ported 1:1 from `mac-command-bar/tauri-svelte-preview/src/lib/shell/components/LanguageIntelligenceControls.svelte`.
   */
  import { onDestroy } from 'svelte';

  import { appSettingsStore } from '@/shared/config';
  import { Switch } from '@/shared/ui/switch';
  import { languageIntelligenceBar } from '../model/codeEditorLanguageIntelligenceBar.svelte';
  import { readLanguageServerState } from '../model/codeEditorLanguageServerStatus';
  import { toggleLanguageServersEnabled } from '../model/codeEditorSourceIntelligence';

  let busy = $state(false);
  const stopController = new AbortController();
  const stopSignal = stopController.signal;

  onDestroy(() => stopController.abort());

  async function chooseMode(enabled: boolean): Promise<void> {
    if (
      stopSignal.aborted ||
      busy ||
      enabled === appSettingsStore.settings.intelligence.languageServers
    ) {
      return;
    }
    busy = true;
    const result = await toggleLanguageServersEnabled(enabled);
    if (stopSignal.aborted) return;
    if (result.supported) {
      appSettingsStore.settings.intelligence.languageServers = enabled;
    }
    busy = false;
  }

  const hoverText = $derived(
    languageIntelligenceBar.hasProject
      ? [
          languageIntelligenceBar.title,
          `Supercharged: ${appSettingsStore.settings.intelligence.languageServers ? 'on' : 'off'}`
        ]
          .filter((part) => part.length > 0)
          .join(' · ')
      : appSettingsStore.settings.intelligence.languageServers
        ? 'Supercharged is on. A language server starts when you open a supported project file.'
        : 'Editor mode is on. Files keep syntax highlighting without starting a language server.'
  );

  const serverState = $derived(readLanguageServerState(languageIntelligenceBar.status));
  const tone = $derived(
    !appSettingsStore.settings.intelligence.languageServers
      ? 'off'
      : languageIntelligenceBar.hasProject && serverState === 'ready'
        ? 'running'
        : 'waiting'
  );
</script>

<div class="language-switch" data-tone={tone} title={hoverText}>
  <span class="mode-label">Supercharged</span>
  <Switch
    size="sm"
    checked={appSettingsStore.settings.intelligence.languageServers}
    disabled={busy}
    onCheckedChange={(checked) => void chooseMode(checked)}
    aria-label="Supercharged editor"
  />
</div>

<style>
  .language-switch {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    flex: 0 0 auto;
    min-width: max-content;
    height: 100%;
    padding: 0;
    color: var(--color-text-2);
    user-select: none;
  }

  .mode-label {
    font-size: 12px;
    font-weight: 400;
    color: var(--color-text-3);
  }

  .language-switch :global([data-slot='switch']) {
    padding: 0;
  }

  .language-switch[data-tone='off'] :global([data-slot='switch']) {
    background: var(--switch-track-off, var(--color-border));
  }

  .language-switch[data-tone='waiting'] :global([data-slot='switch']) {
    background: var(--switch-track-waiting, var(--color-attention));
  }

  .language-switch[data-tone='running'] :global([data-slot='switch']) {
    background: var(--switch-track-running, var(--color-good));
  }

  .language-switch :global([data-slot='switch-thumb']) {
    background: var(--switch-knob, #ffffff);
  }
</style>
