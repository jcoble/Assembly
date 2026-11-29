<script lang="ts">
  /**
   * SettingsPreferenceControls.svelte — Appearance, Editor, Terminal, and General
   * row controls extracted cleanly from `SettingsDialog.svelte` to stay <= 600 lines.
   */
  import type { LanguageServerId } from '@/shared/api';
  import {
    DEFAULT_THEME_ID,
    MONO_FONTS,
    UI_FONTS,
    getMonoFont,
    mergeFontChoices,
    themeChoices
  } from '@/shared/theme';
  import { Slider } from '@/shared/ui/slider';
  import { Switch } from '@/shared/ui/switch';
  import { TERMINAL_APP_ITEMS } from '../model/settingsRows';
  import {
    PROBLEMS_LOCATIONS,
    PROBLEMS_LOCATION_LABELS,
    selectMonoFont,
    selectTheme,
    selectUiFont,
    settings,
    type ProblemsLocation
  } from '../model/settingsStore.svelte';
  import SettingsSelect from './SettingsSelect.svelte';

  interface Props {
    rowId: string;
    installedFontFamilies: string[];
    installedMonospacedFamilies: string[];
    installedFontNote: string | null;
    languageServersSupported: boolean;
    languageServersNote: string | null;
    languageServerNotes: Partial<Record<LanguageServerId, string>>;
    onMoveProblems: (location: ProblemsLocation) => void;
    onSwitchLanguageServers: (enabled: boolean) => Promise<void>;
    onSwitchLanguageServer: (id: LanguageServerId, enabled: boolean) => Promise<void>;
  }

  let {
    rowId,
    installedFontFamilies,
    installedMonospacedFamilies,
    installedFontNote,
    languageServersSupported,
    languageServersNote,
    languageServerNotes,
    onMoveProblems,
    onSwitchLanguageServers,
    onSwitchLanguageServer
  }: Props = $props();

  const themeItems = themeChoices();
  const uiFontPresets = UI_FONTS.map((font) => ({ value: font.id, label: font.label }));
  const monoFontPresets = MONO_FONTS.map((font) => ({ value: font.id, label: font.label }));
  const terminalFontPresets = MONO_FONTS.filter((font) => font.id !== 'system').map((font) => ({
    value: font.label,
    label: font.label
  }));

  const uiFontItems = $derived(mergeFontChoices(uiFontPresets, installedFontFamilies));
  const monoFontItems = $derived(mergeFontChoices(monoFontPresets, installedMonospacedFamilies));
  const editorFontFamilyItems = $derived(
    mergeFontChoices(monoFontPresets, installedMonospacedFamilies)
  );
  const fontFamilyItems = $derived(
    mergeFontChoices(terminalFontPresets, installedMonospacedFamilies)
  );
  const problemsLocationItems = PROBLEMS_LOCATIONS.map((value) => ({
    value,
    label: PROBLEMS_LOCATION_LABELS[value]
  }));

  const shownThemeId = $derived(
    themeItems.some((item) => item.value === settings.appearance.themeId)
      ? settings.appearance.themeId
      : DEFAULT_THEME_ID
  );

  function setEditorFontFamily(id: string): void {
    const font = getMonoFont(id);
    settings.editor.fontFamily = font.id;
  }
</script>

{#snippet sliderReading(value: number, unit: string)}
  <span class="text-muted-foreground w-12 shrink-0 text-right text-[12px] tabular-nums">
    {value}{unit}
  </span>
{/snippet}

{#snippet languageServerControl(id: LanguageServerId)}
  <div class="flex flex-col items-end gap-1.5">
    <Switch
      checked={settings.intelligence.languageServerEnabled[id]}
      onCheckedChange={(checked) => void onSwitchLanguageServer(id, checked)}
      aria-label={`${id} language server`}
    />
    {#if languageServerNotes[id]}
      <p class="text-right text-[12px] leading-[1.4] text-[var(--color-text-2)]">
        {languageServerNotes[id]}
      </p>
    {/if}
  </div>
{/snippet}

{#if rowId === 'theme'}
  <SettingsSelect
    items={themeItems}
    value={shownThemeId}
    ariaLabel="Theme"
    onChange={(value) => selectTheme(value)}
  />
{:else if rowId === 'ui-font'}
  <div class="flex w-full flex-col items-end gap-1">
    <SettingsSelect
      items={uiFontItems}
      value={settings.appearance.uiFontId}
      ariaLabel="Interface font"
      searchable
      onChange={(value) => selectUiFont(value)}
    />
    {#if installedFontNote}
      <span class="text-right text-[11px] leading-[1.35] text-[var(--color-text-3)]">
        Presets active · {installedFontNote}
      </span>
    {/if}
  </div>
{:else if rowId === 'mono-font'}
  <SettingsSelect
    items={monoFontItems}
    value={settings.appearance.monoFontId}
    ariaLabel="Code font"
    searchable
    onChange={(value) => selectMonoFont(value)}
  />
{:else if rowId === 'app-font-size'}
  <div class="flex items-center gap-3">
    <Slider
      type="single"
      bind:value={settings.appearance.appFontSize}
      min={11}
      max={18}
      step={1}
      aria-label="Interface font size"
    />
    {@render sliderReading(settings.appearance.appFontSize, 'px')}
  </div>
{:else if rowId === 'editor-font-family'}
  <SettingsSelect
    items={editorFontFamilyItems}
    value={getMonoFont(settings.editor.fontFamily).id}
    ariaLabel="Editor font family"
    searchable
    onChange={setEditorFontFamily}
  />
{:else if rowId === 'editor-font-size'}
  <div class="flex items-center gap-3">
    <Slider
      type="single"
      bind:value={settings.editor.fontSize}
      min={10}
      max={24}
      step={1}
      aria-label="Editor font size"
    />
    {@render sliderReading(settings.editor.fontSize, 'px')}
  </div>
{:else if rowId === 'editor-line-height'}
  <div class="flex items-center gap-3">
    <Slider
      type="single"
      bind:value={settings.editor.lineHeight}
      min={14}
      max={36}
      step={1}
      aria-label="Editor line height"
    />
    {@render sliderReading(settings.editor.lineHeight, 'px')}
  </div>
{:else if rowId === 'editor-ligatures'}
  <Switch bind:checked={settings.editor.fontLigatures} aria-label="Font ligatures" />
{:else if rowId === 'terminal-font-family'}
  <SettingsSelect
    items={fontFamilyItems}
    value={settings.terminal.fontFamily}
    ariaLabel="Terminal font family"
    searchable
    onChange={(value) => (settings.terminal.fontFamily = value)}
  />
{:else if rowId === 'terminal-font-size'}
  <div class="flex items-center gap-3">
    <Slider
      type="single"
      bind:value={settings.terminal.fontSize}
      min={10}
      max={24}
      step={1}
      aria-label="Terminal font size"
    />
    {@render sliderReading(settings.terminal.fontSize, 'px')}
  </div>
{:else if rowId === 'terminal-line-height'}
  <div class="flex items-center gap-3">
    <Slider
      type="single"
      bind:value={settings.terminal.lineHeight}
      min={1}
      max={2}
      step={0.1}
      aria-label="Terminal line height"
    />
    {@render sliderReading(Math.round(settings.terminal.lineHeight * 10) / 10, '×')}
  </div>
{:else if rowId === 'terminal-cursor-blink'}
  <Switch bind:checked={settings.terminal.cursorBlink} aria-label="Cursor blink" />
{:else if rowId === 'terminal-app'}
  <SettingsSelect
    items={TERMINAL_APP_ITEMS}
    value={settings.general.terminalApp}
    ariaLabel="External terminal app"
    onChange={(value) => (settings.general.terminalApp = value)}
  />
{:else if rowId === 'problems-location'}
  <SettingsSelect
    items={problemsLocationItems}
    value={settings.panels.problemsLocation}
    ariaLabel="Where the problems list sits"
    onChange={(value) => onMoveProblems(value as ProblemsLocation)}
  />
{:else if rowId === 'language-servers'}
  <div class="flex flex-col items-end gap-1.5">
    <Switch
      checked={settings.intelligence.languageServers}
      disabled={!languageServersSupported}
      onCheckedChange={(checked) => void onSwitchLanguageServers(checked)}
      aria-label="Language servers"
    />
    {#if languageServersNote}
      <p class="text-right text-[12px] leading-[1.4] text-[var(--color-text-2)]">
        {languageServersNote}
      </p>
    {/if}
  </div>
{:else if rowId === 'csharp-language-server'}
  {@render languageServerControl('csharp')}
{:else if rowId === 'typescript-language-server'}
  {@render languageServerControl('typescript')}
{:else if rowId === 'rust-language-server'}
  {@render languageServerControl('rust')}
{/if}
