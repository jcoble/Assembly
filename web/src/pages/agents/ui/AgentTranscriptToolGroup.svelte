<!--
  AgentTranscriptToolGroup.svelte — collapsible tool-call activity group inside the
  sub-agent side transcript ("Worked for 5m 18s · Ran 4 commands · Edited 2 files").
-->
<script lang="ts">
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import FileEdit from '@lucide/svelte/icons/file-edit';
  import FileText from '@lucide/svelte/icons/file-text';
  import Globe from '@lucide/svelte/icons/globe';
  import Search from '@lucide/svelte/icons/search';
  import Terminal from '@lucide/svelte/icons/terminal';
  import Wrench from '@lucide/svelte/icons/wrench';

  import { Chip } from '@/shared/ui/chip';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    formatTranscriptDuration,
    type AgentTranscriptItem,
    type ToolCategory
  } from '../model/agentTranscriptGroups';

  type ToolGroupItem = Extract<AgentTranscriptItem, { kind: 'tool-group' }>;

  interface Props {
    group: ToolGroupItem;
  }

  let { group }: Props = $props();

  function toolCategoryIcon(category: ToolCategory) {
    switch (category) {
      case 'command':
        return Terminal;
      case 'edit':
        return FileEdit;
      case 'read':
        return FileText;
      case 'search':
        return Search;
      case 'web':
        return Globe;
      default:
        return Wrench;
    }
  }
</script>

<details class="tool-group" data-testid="agent-transcript-tool-group">
  <summary class="tool-group-summary">
    <ChevronRight size={13} class="tool-chevron" aria-hidden="true" />
    {#if group.running}
      <WorkingSpinner size={12} />
    {/if}
    <span class="tool-group-label">{group.summaryLabel}</span>
    {#if group.failedCount > 0}
      <Chip tone="bad">{group.failedCount} failed</Chip>
    {/if}
  </summary>
  <ul class="tool-list">
    {#each group.items as tool (tool.seq)}
      {@const Icon = toolCategoryIcon(tool.category)}
      {@const dur = formatTranscriptDuration(tool.durationMs)}
      <li class="tool-row" class:failed={tool.state === 'failed'}>
        <Icon size={12} class="tool-icon" aria-hidden="true" />
        <span class="tool-name">{tool.name}</span>
        {#if tool.command}
          <code class="tool-command">{tool.command}</code>
        {:else if tool.summary && tool.summary !== tool.name}
          <span class="tool-summary">{tool.summary}</span>
        {/if}
        <span class="tool-meta">
          {#if dur}
            <span class="tool-dur">{dur}</span>
          {/if}
          {#if tool.state === 'started' || tool.state === 'running'}
            <WorkingSpinner size={11} />
          {:else if tool.state === 'failed'}
            <span class="tool-fail">failed</span>
          {/if}
        </span>
      </li>
    {/each}
  </ul>
</details>

<style>
  .tool-group {
    border-radius: 8px;
    border: 1px solid var(--color-border);
    background: color-mix(in srgb, var(--color-elevated) 55%, transparent);
    min-width: 0;
    width: 100%;
    max-width: 100%;
    box-sizing: border-box;
    overflow: hidden;
  }

  .tool-group-summary {
    display: flex;
    align-items: flex-start;
    gap: 6px;
    padding: 6px 8px;
    cursor: pointer;
    list-style: none;
    font-size: 12px;
    line-height: 1.35;
    color: var(--color-text-2);
    user-select: none;
    min-width: 0;
    max-width: 100%;
    box-sizing: border-box;
  }

  .tool-group-summary::-webkit-details-marker {
    display: none;
  }

  .tool-group-summary:hover {
    color: var(--color-text);
  }

  .tool-group :global(.tool-chevron) {
    flex-shrink: 0;
    margin-top: 2px;
    transition: transform 140ms ease;
    color: var(--color-text-3);
  }

  .tool-group[open] :global(.tool-chevron) {
    transform: rotate(90deg);
  }

  .tool-group-label {
    flex: 1;
    min-width: 0;
    overflow-wrap: anywhere;
  }

  .tool-list {
    margin: 0;
    padding: 4px 8px 8px;
    list-style: none;
    display: flex;
    flex-direction: column;
    gap: 5px;
    border-top: 1px solid var(--color-border);
    min-width: 0;
    max-width: 100%;
    box-sizing: border-box;
  }

  .tool-row {
    display: flex;
    align-items: baseline;
    flex-wrap: wrap;
    gap: 4px 6px;
    font-size: 12px;
    line-height: 1.4;
    color: var(--color-text-2);
    min-width: 0;
    max-width: 100%;
    box-sizing: border-box;
    overflow-wrap: anywhere;
  }

  .tool-row.failed {
    color: var(--color-bad);
  }

  .tool-row :global(.tool-icon) {
    flex-shrink: 0;
    align-self: center;
    color: var(--color-text-3);
  }

  .tool-name {
    flex-shrink: 0;
    font-weight: 500;
    color: var(--color-text);
  }

  .tool-command {
    flex: 1 1 120px;
    min-width: 0;
    max-width: 100%;
    padding: 1px 5px;
    border-radius: 4px;
    background: var(--color-bg);
    font: 11.5px/1.4 var(--font-mono);
    color: var(--color-text-2);
    overflow-wrap: anywhere;
    word-break: break-word;
    box-sizing: border-box;
  }

  .tool-summary {
    flex: 1 1 120px;
    min-width: 0;
    max-width: 100%;
    overflow-wrap: anywhere;
    word-break: break-word;
  }

  .tool-meta {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    flex-shrink: 0;
    margin-left: auto;
  }

  .tool-dur {
    font-size: 11px;
    color: var(--color-text-3);
    font-variant-numeric: tabular-nums;
  }

  .tool-fail {
    font-size: 11px;
    font-weight: 600;
    color: var(--color-bad);
  }
</style>
