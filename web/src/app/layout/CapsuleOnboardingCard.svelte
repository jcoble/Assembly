<!--
  CapsuleOnboardingCard.svelte — Spotify-inspired Getting Started (X/5) checklist rendered
  inside CapsuleStatusPopover with a static SVG progress ring and Hide action.
-->
<script lang="ts">
  import Check from '@lucide/svelte/icons/check';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Columns2 from '@lucide/svelte/icons/columns-2';
  import GitPullRequest from '@lucide/svelte/icons/git-pull-request';
  import MessageSquare from '@lucide/svelte/icons/message-square';
  import Server from '@lucide/svelte/icons/server';
  import Sparkles from '@lucide/svelte/icons/sparkles';
  import type { CapsuleState, OnboardingStepAction } from './capsuleModel';

  interface Props {
    capsule: CapsuleState;
    onRunStep: (action: OnboardingStepAction) => void;
    onHide: () => void;
    onViewStatus: () => void;
  }

  let { capsule, onRunStep, onHide, onViewStatus }: Props = $props();

  const ringRadius = 18;
  const ringCircumference = 2 * Math.PI * ringRadius;
  const ringOffset = $derived(
    ringCircumference * (1 - capsule.completedSteps / Math.max(1, capsule.totalSteps))
  );
  const nextStepId = $derived(capsule.steps.find((step) => !step.done)?.id ?? null);

  function stepIcon(action: OnboardingStepAction) {
    switch (action) {
      case 'providers':
        return Sparkles;
      case 'new_chat':
        return MessageSquare;
      case 'open_tab':
        return Columns2;
      case 'github':
        return GitPullRequest;
      case 'add_remote':
        return Server;
    }
  }
</script>

<div class="flex flex-col gap-3 p-3.5">
  <div class="flex items-center justify-between gap-3">
    <div class="flex flex-col gap-0.5">
      <h3 class="text-[16px] font-bold tracking-tight">Getting started</h3>
      <p class="text-[12px] text-[var(--color-text-2)]">Quick wins for your best workflow.</p>
    </div>

    <div class="relative flex size-11 shrink-0 items-center justify-center">
      <svg class="size-11 -rotate-90" viewBox="0 0 44 44" aria-hidden="true">
        <circle cx="22" cy="22" r={ringRadius} fill="none" stroke="var(--color-border)" stroke-width="3.2" />
        <circle
          cx="22"
          cy="22"
          r={ringRadius}
          fill="none"
          stroke="var(--color-accent)"
          stroke-width="3.2"
          stroke-linecap="round"
          stroke-dasharray={ringCircumference}
          stroke-dashoffset={ringOffset}
        />
      </svg>
      <span class="absolute text-[11px] font-bold tabular-nums">
        {capsule.completedSteps}/{capsule.totalSteps}
      </span>
    </div>
  </div>

  <div class="flex flex-col gap-1">
    {#each capsule.steps as step (step.id)}
      {@const StepIcon = stepIcon(step.action)}
      {@const isNext = !step.done && step.id === nextStepId}
      <button
        type="button"
        class="flex w-full items-start gap-2.5 rounded-lg border px-2.5 py-2 text-left transition-colors {step.done
          ? 'hover:bg-accent/50 border-transparent opacity-70'
          : isNext
            ? 'border-emerald-500/35 bg-emerald-500/[0.11] hover:bg-emerald-500/[0.16]'
            : 'hover:bg-accent/50 border-transparent'}"
        data-active-step={isNext ? 'true' : undefined}
        onclick={() => onRunStep(step.action)}
      >
        <span
          class="mt-0.5 inline-flex size-7 shrink-0 items-center justify-center rounded-md {step.done
            ? 'bg-emerald-500/20 text-emerald-400'
            : 'bg-secondary text-foreground'}"
        >
          {#if step.done}
            <Check class="size-3.5" aria-hidden="true" />
          {:else}
            <StepIcon class="size-3.5" aria-hidden="true" />
          {/if}
        </span>
        <div class="flex min-w-0 flex-1 flex-col gap-0.5">
          <span class="text-[12.5px] font-semibold">
            {step.index}. {step.title}
            {#if step.optional && !step.done}
              <span class="font-normal text-[var(--color-text-2)]"> · Optional</span>
            {/if}
          </span>
          <span class="text-[12px] leading-[1.35] text-[var(--color-text-2)]">
            {step.description}
          </span>
        </div>
        {#if !step.done}
          <ChevronRight class="mt-1.5 size-3.5 shrink-0 text-[var(--color-text-3)]" aria-hidden="true" />
        {/if}
      </button>
    {/each}
  </div>

  <div class="border-border/50 flex items-center justify-between border-t pt-2">
    <button
      type="button"
      class="text-[12px] text-[var(--color-text-2)] transition-colors hover:text-[var(--color-text)]"
      onclick={onHide}
    >
      Hide checklist
    </button>
    <button
      type="button"
      class="text-[12px] font-medium text-[var(--color-text)] transition-colors hover:opacity-80"
      onclick={onViewStatus}
    >
      View agents &amp; machines →
    </button>
  </div>
</div>
