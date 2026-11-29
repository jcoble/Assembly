<script lang="ts">
  import ChevronsUpDown from '@lucide/svelte/icons/chevrons-up-down';
  import Plus from '@lucide/svelte/icons/plus';
  import type { GitDiffRecord } from '@/entities/git-repository';
  import {
    hasGrammar,
    highlightSource,
    languageForPath,
    plainHighlightedLines,
    type HighlightedLine
  } from '@/shared/lib';
  import type { DiffRow, SplitRow } from '../model/diffRows';
  import type { DiffLine } from '../model/parseUnifiedDiff';

  const LINE_PX = 20;
  const BAR_PX = 28;
  const SIDES = ['left', 'right'] as const;

  interface Props {
    file: GitDiffRecord;
    rows: readonly DiffRow[];
    pairs: readonly SplitRow[] | null;
    onOpenLine?: (relativePath: string, line: number | null) => void;
    onLineComment?: (relativePath: string, side: 'LEFT' | 'RIGHT', line: number) => void;
    onOpenGap: (file: GitDiffRecord, key: string) => void;
  }

  let { file, rows, pairs, onOpenLine, onLineComment, onOpenGap }: Props = $props();

  const spans = $derived.by(() => {
    const language = languageForPath(file.relativePath);
    const out = new Map<DiffLine, HighlightedLine>();
    let run: DiffLine[] = [];
    const flush = () => {
      const source = run.map((line) => line.text).join('\n');
      let scanned = hasGrammar(language)
        ? highlightSource(source, language)
        : plainHighlightedLines(source);
      if (scanned.length !== run.length) scanned = plainHighlightedLines(source);
      run.forEach((line, index) => out.set(line, scanned[index] ?? []));
      run = [];
    };
    for (const row of rows) {
      if (row.kind !== 'line') flush();
      else if (row.line.kind !== 'note') run.push(row.line);
    }
    flush();
    return out;
  });

  function heightOf(items: readonly (DiffRow | SplitRow)[]): number {
    return items.reduce(
      (total, row) => total + (row.kind === 'gap' ? BAR_PX : row.kind === 'label' ? 24 : LINE_PX),
      0
    );
  }

  function marker(line: DiffLine): string {
    return line.kind === 'added' ? '+' : line.kind === 'removed' ? '-' : ' ';
  }

  function gapText(count: number | null): string {
    if (count === null) return 'More unchanged lines may follow';
    return `${count} unmodified ${count === 1 ? 'line' : 'lines'}`;
  }
</script>

{#snippet code(line: DiffLine)}
  {#if line.kind === 'note'}<span class="note">{line.text}</span>{:else}{#each spans.get(line) ?? [] as span}<span class={span.className}>{span.value}</span>{/each}{/if}
{/snippet}

{#snippet addComment(side: 'LEFT' | 'RIGHT', line: number | null)}
  {#if onLineComment && line !== null}
    <button
      type="button"
      class="add-comment"
      aria-label={`Comment on line ${line}`}
      title="Comment on this line"
      onclick={() => onLineComment?.(file.relativePath, side, line)}
    >
      <Plus size={12} aria-hidden="true" />
    </button>
  {/if}
{/snippet}

{#snippet gapBar(row: DiffRow | SplitRow, showText: boolean)}
  {#if row.kind === 'gap'}
    <button
      type="button"
      class="gap"
      disabled={!row.expandable || !showText}
      onclick={() => onOpenGap(file, row.key)}
    >
      {#if showText}
        <span class="gap-inner"><ChevronsUpDown size={13} aria-hidden="true" />{gapText(row.count)}</span>
      {/if}
    </button>
  {:else if row.kind === 'label'}
    <div class="label">{showText ? row.text : ''}</div>
  {/if}
{/snippet}

{#if pairs}
  <div class="body split" style:contain-intrinsic-size={`auto ${heightOf(pairs)}px`}>
    {#each SIDES as side (side)}
      <div class="scroll">
        <div class="lines">
          {#each pairs as row, index (index)}
            {#if row.kind === 'pair'}
              {@const line = side === 'left' ? row.left : row.right}
              {#if line}
                <div
                  class="row {line.kind}"
                  role="presentation"
                  ondblclick={() =>
                    onOpenLine?.(file.relativePath, line.afterLine ?? line.beforeLine)}
                >
                  <span class="gutter one">
                    {@render addComment(
                      side === 'left' ? 'LEFT' : 'RIGHT',
                      side === 'left' ? line.beforeLine : line.afterLine
                    )}{(side === 'left' ? line.beforeLine : line.afterLine) ?? ''}
                  </span>
                  <span class="text">{@render code(line)}</span>
                </div>
              {:else}
                <div class="row filler"></div>
              {/if}
            {:else}
              {@render gapBar(row, side === 'left')}
            {/if}
          {/each}
        </div>
      </div>
    {/each}
  </div>
{:else}
  <div class="body scroll" style:contain-intrinsic-size={`auto ${heightOf(rows)}px`}>
    <div class="lines">
      {#each rows as row, index (index)}
        {#if row.kind === 'line'}
          <div
            class="row {row.line.kind}"
            role="presentation"
            ondblclick={() =>
              onOpenLine?.(file.relativePath, row.line.afterLine ?? row.line.beforeLine)}
          >
            <span class="gutter">
              {@render addComment(
                row.line.kind === 'removed' ? 'LEFT' : 'RIGHT',
                row.line.kind === 'removed' ? row.line.beforeLine : row.line.afterLine
              )}<span>{row.line.beforeLine ?? ''}</span><span>{row.line.afterLine ?? ''}</span><span class="mark">{marker(row.line)}</span>
            </span>
            <span class="text">{@render code(row.line)}</span>
          </div>
        {:else}
          {@render gapBar(row, true)}
        {/if}
      {/each}
    </div>
  </div>
{/if}

<style>
  .body { padding: 6px 0; content-visibility: auto; }
  .split { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); gap: 1px; background: var(--color-border); }
  .scroll { overflow-x: auto; overscroll-behavior-x: contain; scrollbar-width: thin; scrollbar-color: var(--scrollbar-thumb) transparent; }
  .split > .scroll { overflow-x: scroll; overflow-y: hidden; background: var(--color-bg); }
  .lines { width: max-content; min-width: 100%; font: 12px/20px var(--font-mono); tab-size: 4; }
  .row { display: flex; height: 20px; white-space: pre; color: var(--color-text-2); --row-bg: var(--color-bg); background: var(--row-bg); }
  .row.added { --row-bg: color-mix(in srgb, var(--color-good) 12%, var(--color-bg)); }
  .row.removed { --row-bg: color-mix(in srgb, var(--color-bad) 12%, var(--color-bg)); }
  .row.filler { --row-bg: repeating-linear-gradient(135deg, transparent 0 4px, var(--color-border) 4px 5px); }
  .gutter { position: sticky; left: 0; z-index: 1; display: flex; flex: 0 0 auto; padding-right: 8px; background: var(--row-bg); border-left: 3px solid transparent; color: var(--color-text-3); user-select: none; -webkit-user-select: none; }
  .row.added .gutter { border-left-color: var(--color-good); }
  .row.removed .gutter { border-left-color: var(--color-bad); }
  .add-comment { position: absolute; left: 2px; top: 2px; display: grid; place-items: center; width: 16px; height: 16px; padding: 0; border: 0; border-radius: 4px; background: var(--color-live); color: var(--color-bg); cursor: pointer; opacity: 0; }
  .row:hover .add-comment, .add-comment:focus-visible { opacity: 1; }
  .gutter > span { width: 44px; text-align: right; }
  .gutter > .mark { width: 20px; text-align: center; }
  .gutter.one { width: 52px; justify-content: flex-end; }
  .text { padding-right: 16px; }
  .text .keyword { color: var(--color-accent); }
  .text .string { color: var(--color-good); }
  .text .comment { color: var(--color-text-3); font-style: italic; }
  .text .number { color: var(--color-attention); }
  .text .type { color: var(--color-live); }
  .text .note { color: var(--color-text-3); font-style: italic; }
  .gap, .label { display: block; width: 100%; height: 28px; margin: 0; padding: 0; border: 0; background: var(--color-surface); color: var(--color-text-3); font-family: var(--font-ui); font-size: 12px; line-height: 28px; text-align: left; }
  .gap-inner { position: sticky; left: 0; display: inline-flex; align-items: center; gap: 8px; padding: 0 12px; }
  .gap:not(:disabled) { cursor: pointer; }
  .gap:not(:disabled):hover { background: var(--color-hover); color: var(--color-text); }
  .gap:focus-visible { outline: 2px solid var(--color-focus-solid); outline-offset: -2px; }
  .label { height: 24px; padding: 0 12px; line-height: 24px; font-size: 12px; letter-spacing: 0.06em; text-transform: uppercase; }
</style>
