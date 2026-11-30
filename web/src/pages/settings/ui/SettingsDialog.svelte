<!-- Settings screen using the shared row layout and .NET-backed settings store. -->
<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import RotateCcw from '@lucide/svelte/icons/rotate-ccw';
  import Search from '@lucide/svelte/icons/search';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import {
    setLanguageServerEnabled,
    setLanguageServersEnabled,
    type LanguageServerId
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import * as AlertDialog from '@/shared/ui/alert-dialog';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { Input } from '@/shared/ui/input';
  import { listInstalledFontFamilies } from '../api/settingsAuxSocket';
  import {
    SETTINGS_SECTIONS,
    filterSettingsRows,
    groupSectionCards,
    rowMeta
  } from '../model/settingsRows';
  import {
    defaultSettings,
    resetSettings,
    selectMonoFont,
    selectTheme,
    selectUiFont,
    settings,
    type ProblemsLocation,
    type SettingsSection
  } from '../model/settingsStore.svelte';
  import { utilityModelStore } from '../model/utilityModelStore.svelte';
  import HelperSessionSettings from './HelperSessionSettings.svelte';
  import ProviderList from './ProviderList.svelte';
  import SettingsGitHubCard from './SettingsGitHubCard.svelte';
  import SettingsPreferenceControls from './SettingsPreferenceControls.svelte';
  import SettingsUpdatesControls from './SettingsUpdatesControls.svelte';
  import SettingsUtilityModelControls from './SettingsUtilityModelControls.svelte';

  interface Props {
    /** Whether the settings screen is showing. */
    open?: boolean;
    onProblemsLocationChange?: (location: ProblemsLocation) => void;
    onClose?: () => void;
    /** Optional slot for the separate Remote Connections track. */
    remoteConnections?: Snippet;
    /** The section on screen; the host sets it to open Settings at one section. */
    activeSection?: string;
    /** The search text; the host clears it when it opens at a section. */
    query?: string;
  }

  let {
    open = $bindable(false),
    onProblemsLocationChange,
    onClose,
    remoteConnections,
    activeSection = $bindable('appearance'),
    query = $bindable('')
  }: Props = $props();

  const WIDE_ROWS = new Set([
    'app-font-size',
    'editor-font-size',
    'editor-line-height',
    'terminal-font-size',
    'terminal-line-height',
    'provider-updates',
    'provider-cli-updates',
    'helper-key'
  ]);

  let installedFontFamilies = $state<string[]>([]);
  let installedMonospacedFamilies = $state<string[]>([]);
  let installedFontNote = $state<string | null>(null);
  let searchField = $state<HTMLElement | null>(null);
  let resetSectionPending = $state<'appearance' | 'editor' | 'terminal' | 'general' | null>(null);
  let languageServersNote = $state<string | null>(null);
  let languageServersSupported = $state(true);
  let languageServerNotes = $state<Partial<Record<LanguageServerId, string>>>({});

  const resetSectionLabel = $derived(
    SETTINGS_SECTIONS.find((section) => section.id === resetSectionPending)?.label ?? ''
  );
  const matches = $derived(filterSettingsRows(query));
  const searching = $derived(query.trim().length > 0);
  const shownSections = $derived(
    SETTINGS_SECTIONS.filter((section) => groupSectionCards(section.id, matches).length > 0)
  );
  const shownSection = $derived(
    shownSections.find((section) => section.id === activeSection) ?? shownSections[0] ?? null
  );
  const shownCards = $derived(
    shownSection ? groupSectionCards(shownSection.id, matches) : []
  );
  const remoteMachines = $derived(
    machineDirectoryStore.list.filter(
      (machine) => !machine.local && machine.kind !== 'local' && Boolean(machine.name)
    )
  );

  const fontScope = createAbortScope();
  $effect(() => untrack(() => () => fontScope.dispose()));

  async function loadInstalledFonts(signal: AbortSignal): Promise<void> {
    try {
      const installed = await listInstalledFontFamilies(signal);
      if (signal.aborted || !open) return;
      installedFontFamilies = installed.families;
      installedMonospacedFamilies = installed.monospacedFamilies;
      installedFontNote = null;
    } catch (error) {
      if (signal.aborted) return;
      installedFontNote = presentError(error).summary;
    }
  }

  function moveProblems(location: ProblemsLocation): void {
    settings.panels.problemsLocation = location;
    onProblemsLocationChange?.(location);
  }

  async function switchLanguageServers(enabled: boolean): Promise<void> {
    const before = settings.intelligence.languageServers;
    settings.intelligence.languageServers = enabled;
    try {
      const result = await setLanguageServersEnabled(enabled);
      languageServersSupported = true;
      languageServersNote = result.message || null;
    } catch (error) {
      settings.intelligence.languageServers = before;
      languageServersNote = presentError(error).summary;
    }
  }

  async function switchLanguageServer(id: LanguageServerId, enabled: boolean): Promise<void> {
    const before = settings.intelligence.languageServerEnabled[id];
    settings.intelligence.languageServerEnabled[id] = enabled;
    try {
      const result = await setLanguageServerEnabled(id, enabled);
      languageServerNotes = { ...languageServerNotes, [id]: result.message };
    } catch (error) {
      settings.intelligence.languageServerEnabled[id] = before;
      languageServerNotes = { ...languageServerNotes, [id]: presentError(error).summary };
    }
  }

  async function resetSection(
    section: 'appearance' | 'editor' | 'terminal' | 'general'
  ): Promise<void> {
    if (section === 'general') {
      resetSettings('general');
      resetSettings('panels');
      resetSettings('intelligence');
      onProblemsLocationChange?.(settings.panels.problemsLocation);
      const defaults = defaultSettings().intelligence;
      await switchLanguageServers(defaults.languageServers);
      for (const id of ['csharp', 'typescript', 'rust'] as const) {
        await switchLanguageServer(id, defaults.languageServerEnabled[id]);
      }
    } else {
      resetSettings(section as SettingsSection);
    }
    if (section === 'appearance') {
      selectTheme(settings.appearance.themeId);
      selectUiFont(settings.appearance.uiFontId);
      selectMonoFont(settings.appearance.monoFontId);
    }
  }

  async function confirmSectionReset(): Promise<void> {
    const section = resetSectionPending;
    resetSectionPending = null;
    if (section) await resetSection(section);
  }

  function backToApp(): void {
    open = false;
    onClose?.();
  }

  function onWindowKeyDown(event: KeyboardEvent): void {
    if (!open || resetSectionPending !== null || event.key !== 'Escape' || event.defaultPrevented) {
      return;
    }
    event.preventDefault();
    backToApp();
  }

  $effect(() => {
    if (open) {
      untrack(() => searchField?.focus());
    }
  });

  $effect(() => {
    if (!open) {
      installedFontFamilies = [];
      installedMonospacedFamilies = [];
      return;
    }
    untrack(() => {
      void loadInstalledFonts(fontScope.next());
      void utilityModelStore.load();
    });
  });
</script>

<svelte:window onkeydown={onWindowKeyDown} />

{#snippet settingRow(id: string, control: Snippet)}
  {@const meta = rowMeta(id)}
  {@const wide = WIDE_ROWS.has(id)}
  <div
    class="border-border/60 flex gap-6 border-b px-4 py-3 last:border-b-0 {wide
      ? 'flex-col items-stretch'
      : 'items-center justify-between'}"
    data-setting={id}
  >
    <div class="flex min-w-0 flex-col gap-1">
      <span class="text-[13px] leading-[1.3] font-medium">{meta.title}</span>
      <span class="text-[12px] leading-[1.45] text-[var(--color-text-3)]">{meta.description}</span>
    </div>
    <div class={wide ? 'w-full' : 'flex w-[220px] shrink-0 justify-end'}>
      {@render control()}
    </div>
  </div>
{/snippet}

{#if open}
  <div
    class="settings-screen"
    role="dialog"
    aria-modal="true"
    aria-label="Settings"
    data-occludes-chat=""
  >
    <header class="border-border/70 flex items-center gap-3 border-b py-2.5 pr-4 pl-20">
      <span class="text-[13px] font-semibold">Settings</span>
      <div class="flex-1 self-stretch" data-window-drag-region aria-hidden="true"></div>
      <div class="relative w-[280px]">
        <Search
          aria-hidden="true"
          class="text-muted-foreground pointer-events-none absolute top-1/2 left-2.5 size-3.5 -translate-y-1/2"
        />
        <Input
          bind:ref={searchField}
          bind:value={query}
          type="search"
          placeholder="Search settings"
          aria-label="Search settings"
          class="h-7 pl-7"
        />
      </div>
    </header>

    <div class="flex min-h-0 flex-1">
      <nav class="border-border/70 flex w-[208px] shrink-0 flex-col border-r">
        <div class="min-h-0 flex-1 overflow-y-auto px-2 py-3">
          {#each shownSections as section, index (section.id)}
            {@const newGroup = index === 0 || shownSections[index - 1].group !== section.group}
            {#if newGroup}
              <div
                class="text-muted-foreground px-2 pb-1 text-[11px] font-medium tracking-wide uppercase {index >
                0
                  ? 'pt-4'
                  : ''}"
              >
                {section.group}
              </div>
            {/if}
            {@const Icon = section.icon}
            <button
              type="button"
              class="focus-visible:ring-ring/50 mb-0.5 flex h-8 w-full items-center gap-2 rounded-lg px-2 text-left text-[13px] transition-colors outline-none focus-visible:ring-3 {shownSection?.id ===
              section.id
                ? 'bg-secondary text-foreground'
                : 'text-muted-foreground hover:bg-accent/60 hover:text-foreground'}"
              aria-current={shownSection?.id === section.id ? 'page' : undefined}
              onclick={() => (activeSection = section.id)}
            >
              <Icon aria-hidden="true" class="size-4" />
              {section.label}
            </button>
          {/each}
        </div>
        <div class="border-border/70 border-t p-2">
          <Button
            variant="ghost"
            size="sm"
            onclick={backToApp}
            class="w-full justify-start gap-1.5 px-2"
          >
            <ArrowLeft aria-hidden="true" />
            Back to app
          </Button>
        </div>
      </nav>

      <main class="min-w-0 flex-1 overflow-y-auto px-6 py-5">
        {#if !shownSection}
          <p class="text-muted-foreground text-[13px]">Nothing matches “{query.trim()}”.</p>
        {:else}
          <div class="mx-auto flex w-full max-w-[720px] flex-col gap-5">
            <div class="flex items-center justify-between gap-4">
              <div class="flex flex-col gap-1">
                <h2 class="text-[15px] leading-[1.3] font-semibold">{shownSection.label}</h2>
                {#if searching}
                  <p class="text-muted-foreground text-[12px]">
                    Showing the rows that match “{query.trim()}”.
                  </p>
                {/if}
              </div>
              {#if shownSection.id !== 'agents' && shownSection.id !== 'helper' && shownSection.id !== 'updates' && shownSection.id !== 'connections' && shownSection.id !== 'plugins'}
                <Button
                  variant="ghost"
                  size="sm"
                  onclick={() =>
                    (resetSectionPending = shownSection.id as
                      | 'appearance'
                      | 'editor'
                      | 'terminal'
                      | 'general')}
                  class="gap-1.5"
                >
                  <RotateCcw aria-hidden="true" />
                  Reset section
                </Button>
              {/if}
            </div>

            {#each shownCards as card (card.name)}
              <section class="flex flex-col gap-2">
                <h3 class="text-muted-foreground px-1 text-[12px] font-medium">{card.name}</h3>
                <div class="border-border/70 bg-card rounded-xl border">
                  {#each card.rowIds as id (id)}
                    {#if id === 'providers'}
                      <ProviderList />
                    {:else if id === 'github-account'}
                      <SettingsGitHubCard />
                    {:else if id === 'api-endpoints' || id === 'plugins'}
                      <EmptyState
                        title={id === 'plugins' ? 'No plugins installed' : 'No API endpoints'}
                        class="py-5"
                      />
                    {:else if id === 'remote-connections'}
                      {#if remoteConnections}
                        {@render remoteConnections()}
                      {:else}
                        <div class="flex flex-col gap-3 p-4" data-testid="remote-connections-slot">
                          {#if remoteMachines.length === 0}
                            <EmptyState
                              title="No remote machines saved"
                              body="Remote SSH connection management wires in the dedicated Remote Connections track."
                              class="py-3"
                            />
                          {:else}
                            {#each remoteMachines as machine (machine.name)}
                              <div
                                class="bg-secondary/40 flex items-center justify-between gap-3 rounded-lg px-3 py-2"
                              >
                                <div class="flex min-w-0 flex-col">
                                  <span class="text-[13px] font-medium">{machine.name}</span>
                                  {#if machine.ssh}
                                    <span class="text-muted-foreground font-mono text-[12px]">
                                      {machine.ssh}
                                    </span>
                                  {/if}
                                </div>
                                <Chip tone={isMachineConnected(machine) ? 'good' : 'neutral'}>
                                  {isMachineConnected(machine) ? 'Connected' : 'Disconnected'}
                                </Chip>
                              </div>
                            {/each}
                            <p class="text-muted-foreground text-[12px]">
                              Adding, editing, and connecting saved machines wires in the Remote
                              Connections track.
                            </p>
                          {/if}
                        </div>
                      {/if}
                    {:else if id === 'helper_auto_done_minutes'}
                      {#snippet helperAutoDone()}<HelperSessionSettings setting="helper_auto_done_minutes" />{/snippet}
                      {@render settingRow(id, helperAutoDone)}
                    {:else if id === 'helpers_per_session'}
                      {#snippet helperLimit()}<HelperSessionSettings setting="helpers_per_session" />{/snippet}
                      {@render settingRow(id, helperLimit)}
                    {:else if id === 'app-update-check' || id === 'app-update-install' || id === 'provider-updates' || id === 'provider-cli-updates'}
                      {#snippet updateRow()}<SettingsUpdatesControls rowId={id} />{/snippet}
                      {@render settingRow(id, updateRow)}
                    {:else if id === 'helper-route' || id === 'helper-vendor' || id === 'helper-model' || id === 'helper-key' || id === 'helper-test'}
                      {#snippet helperRow()}<SettingsUtilityModelControls rowId={id} />{/snippet}
                      {@render settingRow(id, helperRow)}
                    {:else}
                      {#snippet prefRow()}
                        <SettingsPreferenceControls
                          rowId={id}
                          {installedFontFamilies}
                          {installedMonospacedFamilies}
                          {installedFontNote}
                          {languageServersSupported}
                          {languageServersNote}
                          {languageServerNotes}
                          onMoveProblems={moveProblems}
                          onSwitchLanguageServers={switchLanguageServers}
                          onSwitchLanguageServer={switchLanguageServer}
                        />
                      {/snippet}
                      {@render settingRow(id, prefRow)}
                    {/if}
                  {/each}
                </div>
              </section>
            {/each}
          </div>
        {/if}
      </main>
    </div>
  </div>
{/if}

<AlertDialog.Root
  open={resetSectionPending !== null}
  onOpenChange={(next) => {
    if (!next) resetSectionPending = null;
  }}
>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Reset {resetSectionLabel} settings?</AlertDialog.Title>
      <AlertDialog.Description>
        This replaces every setting in {resetSectionLabel} with its default. Your current choices will
        be lost.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={() => void confirmSectionReset()}>
        Reset
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<style>
  .settings-screen {
    position: fixed;
    inset: 0;
    z-index: 200;
    display: flex;
    flex-direction: column;
    background: var(--color-bg);
    color: var(--color-text);
  }
</style>
