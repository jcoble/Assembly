<script lang="ts">
  import { untrack } from 'svelte';
  import { isSocketAbort } from '@/shared/api';
  import { PREFERENCE_KEYS, preferencesStore } from '@/shared/config';
  import { createAbortScope } from '@/shared/lib';
  import { Input } from '@/shared/ui/input';

  type HelperSetting = 'helper_auto_done_minutes' | 'helpers_per_session';
  let { setting }: { setting: HelperSetting } = $props();

  const spec = $derived(
    {
      helper_auto_done_minutes: {
        prefKey: PREFERENCE_KEYS.helperAutoDoneMinutes,
        label: 'Mark finished helpers Done after',
        min: 0,
        max: undefined,
        fallback: 60
      },
      helpers_per_session: {
        prefKey: PREFERENCE_KEYS.helpersPerSession,
        label: 'Helpers per session',
        min: 1,
        max: 10,
        fallback: 5
      }
    }[setting]
  );

  const scope = createAbortScope();
  $effect(() => untrack(() => () => scope.dispose()));

  let note = $state<string | null>(null);

  const storedValue = $derived.by(() => {
    const raw = preferencesStore.get<unknown>(spec.prefKey);
    if (typeof raw === 'number' && Number.isFinite(raw)) return raw;
    return spec.fallback;
  });

  const loaded = $derived(preferencesStore.loaded);

  async function save(event: Event): Promise<void> {
    const input = event.currentTarget as HTMLInputElement;
    if (!input.checkValidity()) {
      input.reportValidity();
      return;
    }
    const nextValue = input.valueAsNumber;
    const signal = scope.next();
    try {
      await preferencesStore.set(spec.prefKey, nextValue, { signal });
      if (!signal.aborted) note = null;
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        note = error instanceof Error ? error.message : String(error);
      }
    }
  }
</script>

<div class="flex w-full flex-col gap-1.5">
  <Input
    type="number"
    min={spec.min}
    max={spec.max}
    step={1}
    required
    aria-label={spec.label}
    value={storedValue}
    disabled={!loaded}
    onchange={save}
  />
  {#if note}<p class="text-[12px] text-[var(--color-bad)]" role="alert">{note}</p>{/if}
</div>
