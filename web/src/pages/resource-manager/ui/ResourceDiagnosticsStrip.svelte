<script lang="ts">
  /**
   * ResourceDiagnosticsStrip.svelte — process category totals and lifecycle counts.
   */
  import type { resourceDiagnostics } from '../model/resourceDiagnostics.svelte.ts';
  import type { ResourceSample } from '../model/resourceSampleTypes.ts';
  import { formatResourceBytes } from '../model/resourceSampleViewModel.ts';

  interface Props {
    native: ResourceSample | null;
    frontend: typeof resourceDiagnostics | null;
  }

  let { native, frontend }: Props = $props();
</script>

{#if native}
  <section class="diagnostic-strip" aria-label="Assembly physical process footprint">
    {#each native.processCategories as category (category.label)}
      <span>
        <strong>{formatResourceBytes(category.physicalFootprintBytes)}</strong>
        {category.label}
      </span>
    {/each}
  </section>
  <section class="diagnostic-strip" aria-label="Assembly lifecycle counts">
    <span><strong>{native.diagnostics.conversations.durableSessionRows}</strong> SQLite sessions</span>
    <span><strong>{native.diagnostics.conversations.liveSessionOverlays}</strong> overlays</span>
    <span><strong>{native.diagnostics.conversations.liveRuntimeHandles}</strong> ACP runtimes</span>
    <span><strong>{native.diagnostics.conversations.sidecarProcesses}</strong> sidecars</span>
    <span><strong>{native.diagnostics.conversations.activeTurns}</strong> active turns</span>
    <span><strong>{native.diagnostics.database.sessionStoreOpenHandles}</strong> DB handles</span>
    <span><strong>{native.diagnostics.database.sessionStoreActiveReads}</strong> DB reads</span>
    <span><strong>{native.diagnostics.database.sessionStoreActiveWrites}</strong> DB writes</span>
    <span><strong>{native.diagnostics.terminals.userPtys}</strong> user PTYs</span>
    <span><strong>{native.diagnostics.terminals.agentToolPtys}</strong> tool PTYs</span>
    <span><strong>{native.diagnostics.terminals.transcriptProjections}</strong> transcript projections</span>
    <span><strong>{native.diagnostics.streams.workers}</strong> stream workers</span>
    <span><strong>{native.diagnostics.streams.channels}</strong> projection channels</span>
    <span><strong>{native.diagnostics.streams.queuedFrames}</strong> queued frames</span>
    <span><strong>{native.diagnostics.streams.queuedBytes}</strong> queued bytes</span>
    <span><strong>{native.diagnostics.languageServers.runningProcesses}</strong> LSPs</span>
    <span><strong>{native.diagnostics.browser.nativeViews}</strong> browser views</span>
  </section>
{/if}

{#if import.meta.env.DEV && frontend}
  <section class="diagnostic-strip" aria-label="Frontend lifecycle counts">
    <span><strong>{frontend.loadedConversationProjections}</strong> loaded conversations</span>
    <span><strong>{frontend.loadedConversationEventCount}</strong> conversation events</span>
    <span><strong>{frontend.conversationRenderedRows}</strong> rendered turn rows</span>
    <span><strong>{frontend.fileWatchers}</strong> file watchers</span>
    <span><strong>{frontend.objectUrls}</strong> object URLs</span>
    <span><strong>{frontend.loadedTreeNodes}</strong> tree nodes</span>
    <span><strong>{frontend.loadedGitHistoryRows}</strong> Git rows</span>
    <span><strong>{frontend.activeDiffs}</strong> active diffs</span>
    <span><strong>{frontend.terminalViews}</strong> terminal views</span>
    <span><strong>{frontend.codeMirrorEditorViews}</strong> mounted EditorViews</span>
    <span><strong>{frontend.codeMirrorEditorStates}</strong> retained EditorStates</span>
    <span><strong>{frontend.openTabDocumentBytes}</strong> open-tab bytes</span>
  </section>
{/if}

<style>
  .diagnostic-strip {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
    padding: 8px 12px;
    border-bottom: 1px solid var(--color-border);
    background: var(--color-bg);
  }

  .diagnostic-strip span {
    display: inline-flex;
    align-items: baseline;
    gap: 4px;
    min-height: 24px;
    padding: 3px 7px;
    border: 1px solid var(--color-border);
    border-radius: 4px;
    color: var(--color-text-2);
    background: var(--color-elevated);
    font-size: 12px;
    font-variant-numeric: tabular-nums;
  }

  .diagnostic-strip strong {
    color: var(--color-text);
    font-weight: 650;
  }
</style>
