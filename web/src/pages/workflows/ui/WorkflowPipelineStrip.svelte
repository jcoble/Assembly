<!--
  WorkflowPipelineStrip.svelte — a run's steps as one strip of segments, in
  order. A segment's fill is the step's state; a step that ran more than once
  shows its attempt count.
-->
<script lang="ts">
  import type { ChipTone } from '@/shared/ui/chip';
  import * as Tooltip from '@/shared/ui/tooltip';

  interface Segment {
    key: string;
    title: string;
    tone: ChipTone;
    label: string;
    state: string;
    attempt: number;
  }

  let { segments, onSelect }: { segments: Segment[]; onSelect: (key: string) => void } = $props();

  const fill: Record<ChipTone, string> = {
    good: 'bg-[var(--color-good-bg)] text-[var(--color-good)]',
    bad: 'bg-[var(--color-bad-bg)] text-[var(--color-bad)]',
    live: 'bg-[var(--color-live-bg)] text-[var(--color-live)]',
    attention: 'bg-[var(--color-attention-bg)] text-[var(--color-attention)]',
    neutral: 'bg-muted-foreground/30 text-foreground',
    count: 'bg-secondary text-muted-foreground'
  };

  const focus = $derived.by(() => {
    const now = segments.findIndex((segment) => ['bad', 'attention', 'live', 'neutral'].includes(segment.tone));
    return now >= 0 ? now : segments.findLastIndex((segment) => segment.tone === 'good');
  });

  const describe = (segment: Segment): string =>
    `${segment.title}: ${segment.label}${segment.attempt > 1 ? `, ${segment.attempt} attempts` : ''}`;
</script>

<div class="flex min-w-0 flex-col gap-1">
  <ol class="m-0 flex min-w-0 list-none gap-1 p-0" aria-label="Steps">
    {#each segments as segment, index (segment.key)}
      <li class="flex min-w-0 flex-1">
        <Tooltip.Root>
          <Tooltip.Trigger>
            {#snippet child({ props })}
              <button
                {...props}
                type="button"
                class="flex h-6 min-w-0 flex-1 items-center justify-center rounded-md text-sm leading-none font-medium tabular-nums outline-none transition-[filter] hover:brightness-125 focus-visible:ring-3 focus-visible:ring-ring/50 {fill[segment.tone]}"
                aria-label={describe(segment)}
                onclick={() => onSelect(segment.key)}
              >
                {segment.attempt > 1 ? `×${segment.attempt}` : ''}
              </button>
            {/snippet}
          </Tooltip.Trigger>
          <Tooltip.Content side="top">
            <span class="font-medium">{index + 1}. {segment.title}</span>
            <span class="text-muted-foreground">{segment.label}{segment.attempt > 1 ? ` · ${segment.attempt} attempts` : ''}</span>
          </Tooltip.Content>
        </Tooltip.Root>
      </li>
    {/each}
  </ol>
  {#if focus >= 0}
    {@const segment = segments[focus]}
    <p
      class="min-w-0 truncate text-sm leading-tight"
      class:text-right={focus >= segments.length / 2}
      style={focus < segments.length / 2
        ? `padding-left: calc(${focus} / ${segments.length} * 100%)`
        : `padding-right: calc(${segments.length - 1 - focus} / ${segments.length} * 100%)`}
      aria-hidden="true"
    >
      <span class="font-medium text-foreground">{segment.title}</span>
      <span class="text-muted-foreground"> · {segment.state}</span>
    </p>
  {/if}
</div>
