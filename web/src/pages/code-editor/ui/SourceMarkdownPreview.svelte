<script lang="ts">
  /**
   * Rendered Markdown preview for the Code Editor.
   * Ported 1:1 visually from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/components/SourceMarkdownPreview.svelte`.
   * Task checkboxes flip their single `[ ]`/`[x]` byte in the draft via `onChange`,
   * and `Cmd/Ctrl+S` triggers `onSave`.
   */
  import { onMount } from 'svelte';

  import { highlightCode } from '@/shared/lib';
  import {
    frontmatterRows,
    markdownImageTarget,
    parsePreviewMarkdown,
    splitFrontmatter,
    toggleTaskAt,
    type PreviewInline
  } from '../model/codeEditorMarkdownPreview';

  interface Props {
    path: string;
    projectRoot: string | null;
    content: string;
    fileName: string;
    readOnly?: boolean;
    scrollTop?: number;
    onScroll?: (scrollTop: number) => void;
    onChange?: (content: string) => void;
    onSave?: () => void;
  }

  let {
    path,
    projectRoot,
    content,
    fileName,
    readOnly = false,
    scrollTop = 0,
    onScroll,
    onChange,
    onSave
  }: Props = $props();

  let host: HTMLElement;

  const parts = $derived(splitFrontmatter(content));
  const frontmatter = $derived(frontmatterRows(parts.frontmatter));
  const parsed = $derived(parsePreviewMarkdown(parts.body));

  function toggleTask(event: MouseEvent): void {
    const box = event.currentTarget as HTMLInputElement;
    const boxes = [...host.querySelectorAll<HTMLInputElement>('input.md-task')];
    const offsets = parsed.checkboxOffsets.map((offset) => offset + parts.frontmatter.length);
    const next = toggleTaskAt(content, offsets, boxes.indexOf(box), boxes.length, box.checked);
    if (next === null) box.checked = !box.checked;
    else onChange?.(next);
  }

  function onKeyDown(event: KeyboardEvent): void {
    if (!(event.metaKey || event.ctrlKey) || event.key.toLowerCase() !== 's') return;
    event.preventDefault();
    onSave?.();
  }

  onMount(() => {
    host.scrollTop = scrollTop;
  });
</script>

{#snippet renderInlines(inlines: readonly PreviewInline[])}
  {#each inlines as token, index (index)}
    {#if token.kind === 'text'}
      {token.text}
    {:else if token.kind === 'code'}
      <code>{token.text}</code>
    {:else if token.kind === 'strong'}
      <strong>{token.text}</strong>
    {:else if token.kind === 'em'}
      <em>{token.text}</em>
    {:else if token.kind === 'del'}
      <del>{token.text}</del>
    {:else if token.kind === 'link'}
      <a
        href={token.href}
        target={token.href.startsWith('#') ? undefined : '_blank'}
        rel="noreferrer"
      >
        {token.label}
      </a>
    {:else if token.kind === 'image'}
      {@const target = markdownImageTarget(path, projectRoot, token.href)}
      {#if target?.kind === 'https'}
        <img src={target.url} alt={token.alt} />
      {:else if target?.kind === 'http'}
        <a href={target.url} target="_blank" rel="noreferrer">{token.alt || target.url}</a>
      {:else if target?.kind === 'file'}
        <span class="missing-image" title={target.path}>{token.alt || target.path}</span>
      {:else if token.alt}
        <span class="missing-image">{token.alt}</span>
      {/if}
    {/if}
  {/each}
{/snippet}

<!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
<section
  class="markdown-preview selectable"
  aria-label={`Preview ${fileName}`}
  tabindex="-1"
  bind:this={host}
  onscroll={() => onScroll?.(host.scrollTop)}
  onkeydown={onKeyDown}
>
  <article class="markdown-body">
    {#if frontmatter.length > 0}
      <table class="frontmatter">
        <tbody>
          {#each frontmatter as [key, value], idx (idx)}
            <tr><th>{key}</th><td>{value}</td></tr>
          {/each}
        </tbody>
      </table>
    {/if}

    {#each parsed.blocks as block, blockIndex (blockIndex)}
      {#if block.kind === 'heading'}
        {#if block.level === 1}
          <h1>{@render renderInlines(block.inlines)}</h1>
        {:else if block.level === 2}
          <h2>{@render renderInlines(block.inlines)}</h2>
        {:else if block.level === 3}
          <h3>{@render renderInlines(block.inlines)}</h3>
        {:else if block.level === 4}
          <h4>{@render renderInlines(block.inlines)}</h4>
        {:else if block.level === 5}
          <h5>{@render renderInlines(block.inlines)}</h5>
        {:else}
          <h6>{@render renderInlines(block.inlines)}</h6>
        {/if}
      {:else if block.kind === 'paragraph'}
        <p>{@render renderInlines(block.inlines)}</p>
      {:else if block.kind === 'rule'}
        <hr />
      {:else if block.kind === 'code'}
        {@const highlightedLines = highlightCode(block.code, block.language)}
        <pre><code>{#each highlightedLines as line, lineIdx (lineIdx)}{#each line as span, spanIdx (spanIdx)}{#if span.className === 'plain'}{span.value}{:else}<span class={span.className}>{span.value}</span>{/if}{/each}{#if lineIdx < highlightedLines.length - 1}{'\n'}{/if}{/each}</code></pre>
      {:else if block.kind === 'quote'}
        <blockquote>
          {#each block.lines as line, lineIdx (lineIdx)}
            <p>{@render renderInlines(line)}</p>
          {/each}
        </blockquote>
      {:else if block.kind === 'alert'}
        <div class={`markdown-alert markdown-alert-${block.tone}`}>
          <p class="markdown-alert-title">{block.title}</p>
          {#each block.lines as line, lineIdx (lineIdx)}
            <p>{@render renderInlines(line)}</p>
          {/each}
        </div>
      {:else if block.kind === 'list'}
        {#if block.ordered}
          <ol>
            {#each block.items as item, itemIdx (itemIdx)}
              <li class:task-item={item.task}>
                {#if item.task}
                  <input
                    type="checkbox"
                    class="md-task"
                    checked={item.checked}
                    disabled={readOnly}
                    aria-label="Done"
                    onclick={toggleTask}
                  />
                {/if}
                {@render renderInlines(item.inlines)}
              </li>
            {/each}
          </ol>
        {:else}
          <ul>
            {#each block.items as item, itemIdx (itemIdx)}
              <li class:task-item={item.task}>
                {#if item.task}
                  <input
                    type="checkbox"
                    class="md-task"
                    checked={item.checked}
                    disabled={readOnly}
                    aria-label="Done"
                    onclick={toggleTask}
                  />
                {/if}
                {@render renderInlines(item.inlines)}
              </li>
            {/each}
          </ul>
        {/if}
      {:else if block.kind === 'table'}
        <table>
          <thead>
            <tr>
              {#each block.headers as cell, colIdx (colIdx)}
                <th align={block.aligns[colIdx] ?? undefined}>{@render renderInlines(cell)}</th>
              {/each}
            </tr>
          </thead>
          <tbody>
            {#each block.rows as row, rowIdx (rowIdx)}
              <tr>
                {#each row as cell, colIdx (colIdx)}
                  <td align={block.aligns[colIdx] ?? undefined}>{@render renderInlines(cell)}</td>
                {/each}
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
    {/each}
  </article>
</section>

<style>
  .markdown-preview {
    width: 100%;
    height: 100%;
    min-width: 0;
    min-height: 0;
    overflow: auto;
    contain: layout paint;
    outline: none;
    color: var(--color-text);
    background: var(--color-surface-solid, var(--color-surface));
    scrollbar-width: thin;
    scrollbar-color: var(--scrollbar-thumb) transparent;
  }

  .markdown-body {
    max-width: 920px;
    margin: 0 auto;
    padding: var(--space-5) var(--space-6) var(--space-6);
    font-size: var(--text-body);
    line-height: 1.6;
    overflow-wrap: break-word;
  }

  .markdown-body > :global(:first-child) { margin-top: 0; }
  .markdown-body > :global(:last-child) { margin-bottom: 0; }

  .markdown-body :global(:is(p, ul, ol, dl, blockquote, pre, table, details)) {
    margin: 0 0 var(--space-4);
  }

  .markdown-body :global(:is(h1, h2, h3, h4, h5, h6)) {
    margin: var(--space-5) 0 var(--space-3);
    color: var(--color-text);
    font-weight: var(--text-heading-weight);
    line-height: 1.25;
  }

  .markdown-body :global(h1) {
    padding-bottom: var(--space-2);
    border-bottom: 1px solid var(--color-border);
    font-size: 26px;
  }

  .markdown-body :global(h2) {
    padding-bottom: var(--space-1);
    border-bottom: 1px solid var(--color-border);
    font-size: 20px;
  }

  .markdown-body :global(h3) { font-size: 17px; }
  .markdown-body :global(h4) { font-size: var(--text-body); }
  .markdown-body :global(:is(h5, h6)) { font-size: var(--text-quiet); }
  .markdown-body :global(h6) { color: var(--color-text-2); }

  .markdown-body :global(a) {
    color: var(--color-accent);
    text-decoration: none;
  }

  .markdown-body :global(a:hover) { text-decoration: underline; }
  .markdown-body :global(:is(strong, b)) { font-weight: 650; }

  .markdown-body :global(hr) {
    height: 2px;
    margin: var(--space-5) 0;
    border: 0;
    background: var(--color-border);
  }

  .markdown-body :global(:is(ul, ol)) { padding-left: 2em; }
  .markdown-body :global(:is(ul, ol) :is(ul, ol)) { margin-bottom: 0; }
  .markdown-body :global(li + li) { margin-top: var(--space-1); }
  .markdown-body :global(li > p) { margin-bottom: var(--space-2); }
  .markdown-body :global(li.task-item) { list-style: none; }

  .markdown-body :global(input.md-task) {
    width: 14px;
    height: 14px;
    margin: 0 0.5em 0.2em -1.5em;
    vertical-align: middle;
    accent-color: var(--color-accent);
    cursor: pointer;
  }

  .markdown-body :global(input.md-task:disabled) { cursor: default; }

  .markdown-body :global(blockquote) {
    padding: 0 1em;
    border-left: 4px solid var(--color-border);
    color: var(--color-text-2);
  }

  .markdown-body :global(blockquote > :last-child) { margin-bottom: 0; }

  .markdown-body :global(code) {
    padding: 0.15em 0.4em;
    border-radius: var(--radius-sm);
    background: var(--color-elevated);
    font-family: var(--font-mono);
    font-size: 0.86em;
  }

  .markdown-body :global(pre) {
    overflow: auto;
    padding: var(--space-4);
    border-radius: var(--radius-md);
    background: var(--color-surface);
    font: 13px/1.5 var(--font-mono);
    white-space: pre;
  }

  .markdown-body :global(pre code) {
    padding: 0;
    border-radius: 0;
    background: transparent;
    font: inherit;
  }

  .markdown-body :global(pre .keyword) { color: var(--color-accent); }
  .markdown-body :global(pre .string) { color: var(--color-good); }
  .markdown-body :global(pre .comment) { color: var(--color-text-3); font-style: italic; }
  .markdown-body :global(pre .number) { color: var(--color-attention); }
  .markdown-body :global(pre .type) { color: var(--color-live); }

  .markdown-body :global(table) {
    display: block;
    width: max-content;
    max-width: 100%;
    overflow: auto;
    border-collapse: collapse;
    border-spacing: 0;
  }

  .markdown-body :global(:is(th, td)) {
    padding: 6px 13px;
    border: 1px solid var(--color-border);
    text-align: left;
    vertical-align: top;
  }

  .markdown-body :global(th) {
    background: var(--color-surface);
    font-weight: 600;
  }

  .markdown-body :global(tbody tr:nth-child(2n)) {
    background: color-mix(in srgb, var(--color-surface) 55%, transparent);
  }

  .markdown-body :global(:is(th, td)[align='center']) { text-align: center; }
  .markdown-body :global(:is(th, td)[align='right']) { text-align: right; }

  .frontmatter { font-size: var(--text-quiet); }
  .frontmatter th { color: var(--color-text-2); white-space: nowrap; }
  .frontmatter td { white-space: pre-wrap; }

  .markdown-body :global(img) { max-width: 100%; height: auto; }
  .missing-image { color: var(--color-text-3); font-style: italic; }

  .markdown-body :global(.markdown-alert) {
    margin: 0 0 var(--space-4);
    padding: var(--space-2) var(--space-4);
    border-left: 4px solid var(--alert-color, var(--color-border));
  }

  .markdown-body :global(.markdown-alert > :last-child) { margin-bottom: 0; }
  .markdown-body :global(.markdown-alert-title) {
    margin-bottom: var(--space-1);
    color: var(--alert-color);
    font-weight: 600;
  }

  .markdown-body :global(.markdown-alert-note) { --alert-color: var(--color-live); }
  .markdown-body :global(.markdown-alert-tip) { --alert-color: var(--color-good); }
  .markdown-body :global(.markdown-alert-important) { --alert-color: var(--color-accent); }
  .markdown-body :global(.markdown-alert-warning) { --alert-color: var(--color-attention); }
  .markdown-body :global(.markdown-alert-caution) { --alert-color: var(--color-bad); }
</style>
