<script lang="ts">
  /**
   * Editor footer status bar: language label, symbol count, Supercharged toggle, and file state.
   * Split from `EditorPanel.svelte` to stay well under the 600-line file cap.
   */
  import LanguageIntelligenceControls from './LanguageIntelligenceControls.svelte';

  interface Props {
    language: string;
    symbolCount: number;
    readOnly: boolean;
    isImage: boolean;
    saving: boolean;
    conflict: string | null;
    dirty: boolean;
  }

  let { language, symbolCount, readOnly, isImage, saving, conflict, dirty }: Props = $props();
</script>

<div class="editor-status">
  <b class="status-language">{language}</b>
  {#if symbolCount > 0}
    <span class="status-symbols">
      {symbolCount}
      {symbolCount === 1 ? 'symbol' : 'symbols'}
    </span>
  {/if}
  <span class="status-spacer"></span>
  <LanguageIntelligenceControls />
  <span class="status-state" title={conflict ?? undefined}>
    {#if readOnly}
      outside project
    {:else if isImage}
      preview
    {:else if saving}
      saving
    {:else if conflict}
      conflict
    {:else if dirty}
      unsaved
    {:else}
      editable
    {/if}
  </span>
</div>

<style>
  .editor-status {
    display: flex;
    align-items: center;
    gap: 12px;
    flex: 0 0 auto;
    box-sizing: border-box;
    height: 32px;
    min-width: 0;
    overflow: hidden;
    background: var(--color-surface);
    color: var(--color-text-3);
    font-size: 12px;
    white-space: nowrap;
    padding: 0 16px;
  }

  .editor-status > * { flex: 0 0 auto; }
  .status-language { color: var(--color-text-2); font-weight: 500; text-transform: capitalize; }
  .editor-status > .status-symbols { flex: 0 1 auto; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
  .editor-status > .status-spacer { flex: 1 1 0; min-width: 0; }
</style>
