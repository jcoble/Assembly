<script lang="ts">
  import { highlightCode } from '@/shared/lib';
  import { parseMarkdownBlocks, type MarkdownInline } from './markdownBlocks';

  interface Props {
    text: string;
  }

  let { text }: Props = $props();
  const blocks = $derived(parseMarkdownBlocks(text || ''));
</script>

{#snippet renderInlines(inlines: MarkdownInline[])}
  {#each inlines as token, index (index)}
    {#if token.kind === 'code'}
      <code class="md-inline-code">{token.text}</code>
    {:else if token.kind === 'strong'}
      <strong>{token.text}</strong>
    {:else if token.kind === 'em'}
      <em>{token.text}</em>
    {:else if token.kind === 'link'}
      <a href={token.href} target="_blank" rel="noreferrer">{token.label}</a>
    {:else}
      {token.text}
    {/if}
  {/each}
{/snippet}

<div class="md-view">
  {#each blocks as block, index (index)}
    {#if block.kind === 'heading'}
      <div class={`md-h md-h-${block.level}`}>{@render renderInlines(block.inlines)}</div>
    {:else if block.kind === 'paragraph'}
      <p class="md-p">{@render renderInlines(block.inlines)}</p>
    {:else if block.kind === 'code'}
      {@const lines = highlightCode(block.code, block.language)}
      <pre class="md-pre"><code>{#each lines as line, lineIndex (lineIndex)}{#if lineIndex > 0}{'\n'}{/if}{#each line as span, spanIndex (spanIndex)}<span class={span.className}>{span.value}</span>{/each}{/each}</code></pre>
    {:else if block.kind === 'quote'}
      <blockquote class="md-quote">
        {#each block.lines as line, lineIndex (lineIndex)}
          <p>{@render renderInlines(line)}</p>
        {/each}
      </blockquote>
    {:else if block.kind === 'list'}
      {#if block.ordered}
        <ol class="md-list">
          {#each block.items as item, itemIndex (itemIndex)}
            <li>{@render renderInlines(item)}</li>
          {/each}
        </ol>
      {:else}
        <ul class="md-list">
          {#each block.items as item, itemIndex (itemIndex)}
            <li>{@render renderInlines(item)}</li>
          {/each}
        </ul>
      {/if}
    {:else if block.kind === 'rule'}
      <hr class="md-hr" />
    {/if}
  {/each}
</div>

<style>
  .md-view {
    display: flex;
    flex-direction: column;
    gap: 8px;
    min-width: 0;
    max-width: 100%;
    font-size: 13px;
    line-height: 1.55;
    color: var(--color-text);
    overflow-wrap: anywhere;
  }

  .md-p {
    margin: 0;
    white-space: pre-wrap;
  }

  .md-h {
    font-weight: 600;
    line-height: 1.3;
    margin: 4px 0 0;
  }
  .md-h-1 { font-size: 16px; }
  .md-h-2 { font-size: 15px; }
  .md-h-3 { font-size: 14px; }
  .md-h-4 { font-size: 13px; }

  .md-inline-code {
    padding: 1px 5px;
    border-radius: 4px;
    background: var(--color-elevated);
    font: 12px var(--font-mono);
    color: var(--color-text);
    overflow-wrap: anywhere;
    word-break: break-word;
  }

  .md-pre {
    margin: 0;
    padding: 10px 12px;
    max-width: 100%;
    box-sizing: border-box;
    border-radius: 8px;
    border: 1px solid var(--color-border);
    background: var(--color-bg);
    overflow-x: auto;
    font: 12px/1.5 var(--font-mono);
    color: var(--color-text-2);
  }

  .md-pre .keyword { color: var(--color-accent); }
  .md-pre .string { color: var(--color-good); }
  .md-pre .comment { color: var(--color-text-3); font-style: italic; }
  .md-pre .number { color: var(--color-attention); }
  .md-pre .type { color: var(--color-live); }

  .md-quote {
    margin: 0;
    padding: 2px 0 2px 10px;
    border-left: 2px solid var(--color-border);
    color: var(--color-text-2);
  }
  .md-quote p { margin: 0; }

  .md-list {
    margin: 0;
    padding-left: 20px;
    display: flex;
    flex-direction: column;
    gap: 3px;
  }

  .md-hr {
    border: 0;
    border-top: 1px solid var(--color-border);
    margin: 4px 0;
  }

  .md-view a {
    color: var(--color-live);
    text-decoration: underline;
  }
</style>
