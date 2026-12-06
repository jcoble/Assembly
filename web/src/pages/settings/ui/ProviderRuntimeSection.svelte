<!--
  ProviderRuntimeSection.svelte — T3-style Runtime section for one provider on one machine,
  backed live by `.NET` `providers/runtimeRead`, `providers/runtimeSave`, and `provider_runtime`.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import {
    isSocketAbort,
    readProviderRuntime,
    saveProviderRuntime,
    subscribeProviderRuntime,
    type ProviderRuntimeDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    machine: string;
    provider: string;
    providerName: string;
    customPathMissing?: boolean;
    onResetCustomPath?: () => void;
  }

  let {
    machine,
    provider,
    providerName,
    customPathMissing = false,
    onResetCustomPath
  }: Props = $props();

  const readScope = createAbortScope();
  const saveScope = createAbortScope();

  let runtime = $state<ProviderRuntimeDto | null>(null);
  let loading = $state(false);
  let saving = $state(false);
  let binaryPath = $state('');
  let configHome = $state('');
  let errorMessage = $state('');
  let savedNote = $state('');
  let targetGeneration = 0;

  const targetKey = $derived(`${machine}::${provider}`);

  const originalBinary = $derived(runtime?.settings.binaryPath ?? '');
  const originalConfigHome = $derived(runtime?.settings.configHome ?? '');
  const shadowHome = $derived(runtime?.settings.shadowHome ?? '');
  const launchArguments = $derived(runtime?.settings.launchArguments ?? []);

  const dirty = $derived(
    runtime !== null &&
      (binaryPath.trim() !== originalBinary || configHome.trim() !== originalConfigHome)
  );

  $effect(() => {
    void targetKey;
    const targetMachine = machine;
    const targetProvider = provider;
    return untrack(() => {
      readScope.next();
      saveScope.next();
      targetGeneration += 1;
      const generation = targetGeneration;
      runtime = null;
      loading = false;
      saving = false;
      binaryPath = '';
      configHome = '';
      errorMessage = '';
      savedNote = '';
      if (!targetMachine || !targetProvider) return;
      void loadRuntime(targetMachine, targetProvider, generation);
      return subscribeProviderRuntime(targetMachine, (event) => {
        if (event.type === 'change' && !dirty && !saving) {
          void loadRuntime(targetMachine, targetProvider, generation, runtime !== null);
        }
      });
    });
  });

  $effect(() =>
    untrack(() => () => {
      targetGeneration += 1;
      readScope.dispose();
      saveScope.dispose();
    })
  );

  async function loadRuntime(
    targetMachine: string,
    targetProvider: string,
    generation: number,
    background = false
  ): Promise<void> {
    const signal = readScope.next();
    const expectedTarget = `${targetMachine}::${targetProvider}`;
    if (!background) {
      loading = true;
      errorMessage = '';
    }
    try {
      const data = await readProviderRuntime(
        { machine: targetMachine, provider: targetProvider },
        { signal, key: `providers:runtime:${targetMachine}:${targetProvider}` }
      );
      if (signal.aborted || generation !== targetGeneration || targetKey !== expectedTarget) return;
      runtime = data;
      binaryPath = data.settings.binaryPath ?? '';
      configHome = data.settings.configHome ?? '';
      errorMessage = '';
    } catch (error) {
      if (!signal.aborted && generation === targetGeneration && !isSocketAbort(error)) {
        if (!background || runtime === null) {
          errorMessage = presentError(error).summary;
        }
      }
    } finally {
      if (!signal.aborted && generation === targetGeneration && !background) loading = false;
    }
  }

  function handleReset(): void {
    binaryPath = originalBinary;
    configHome = originalConfigHome;
    errorMessage = '';
    savedNote = '';
  }

  async function handleSave(): Promise<void> {
    const activeRuntime = runtime;
    if (!activeRuntime || saving || !dirty) return;
    const targetMachine = machine;
    const targetProvider = provider;
    const expectedTarget = `${targetMachine}::${targetProvider}`;
    const generation = targetGeneration;
    const signal = saveScope.next();
    saving = true;
    errorMessage = '';
    savedNote = '';
    try {
      const nextBinary = binaryPath.trim() || null;
      const nextHome = configHome.trim() || null;
      const saved = await saveProviderRuntime(
        {
          machine: targetMachine,
          provider: targetProvider,
          expectedRevision: activeRuntime.revision,
          settings: {
            binaryPath: nextBinary,
            configHome: nextHome,
            shadowHome: activeRuntime.settings.shadowHome ?? null,
            launchArguments: [...(activeRuntime.settings.launchArguments ?? [])]
          }
        },
        { signal }
      );
      if (signal.aborted || generation !== targetGeneration || targetKey !== expectedTarget) return;
      runtime = saved;
      binaryPath = saved.settings.binaryPath ?? '';
      configHome = saved.settings.configHome ?? '';
      savedNote = 'Saved';
    } catch (error) {
      if (!signal.aborted && generation === targetGeneration && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted && generation === targetGeneration) saving = false;
    }
  }
</script>

<div class="flex flex-col gap-3" data-testid="provider-runtime-section">
  <div class="flex items-center justify-between gap-2">
    <h4 class="text-[12px] font-semibold tracking-wide text-[var(--color-text-2)] uppercase">
      Runtime
    </h4>
    {#if loading}
      <span class="flex items-center gap-1.5 text-[11px] text-[var(--color-text-3)]">
        <WorkingSpinner size={11} />Loading…
      </span>
    {:else if savedNote && !dirty}
      <span class="text-[11px] text-[var(--color-accent)]">{savedNote}</span>
    {/if}
  </div>

  {#if runtime}
    <div class="border-border/60 divide-border/50 flex flex-col divide-y rounded-lg border">
      <div class="flex flex-col gap-2 px-3 py-2.5 sm:flex-row sm:items-center sm:justify-between">
        <div class="flex min-w-0 flex-col gap-0.5">
          <label for={`binary-${provider}`} class="text-[12.5px] font-medium">Binary path</label>
          <span class="text-[11.5px] text-[var(--color-text-3)]">
            Executable used for {providerName} on this machine.
          </span>
          {#if customPathMissing}
            <span class="text-[11.5px] font-medium text-[var(--color-attention)]">
              Configured binary path missing
            </span>
          {/if}
        </div>
        <div class="flex items-center gap-1.5 sm:justify-end">
          <Input
            id={`binary-${provider}`}
            bind:value={binaryPath}
            placeholder="Auto-detected on PATH"
            disabled={saving}
            class="h-8 font-mono text-[12px] sm:w-[250px] {customPathMissing
              ? 'border-amber-400/70 focus-visible:border-amber-400'
              : ''}"
          />
          {#if customPathMissing}
            <Button
              variant="secondary"
              size="xs"
              disabled={saving}
              onclick={() => {
                if (onResetCustomPath) {
                  onResetCustomPath();
                } else {
                  binaryPath = '';
                  void handleSave();
                }
              }}
              data-testid={`reset-binary-path-${provider}`}
            >
              Reset
            </Button>
          {/if}
        </div>
      </div>

      <div class="flex flex-col gap-2 px-3 py-2.5 sm:flex-row sm:items-center sm:justify-between">
        <div class="flex min-w-0 flex-col gap-0.5">
          <label for={`home-${provider}`} class="text-[12.5px] font-medium">Config home</label>
          <span class="text-[11.5px] text-[var(--color-text-3)]">
            Optional custom config directory for this profile.
          </span>
        </div>
        <Input
          id={`home-${provider}`}
          bind:value={configHome}
          placeholder="Default home"
          disabled={saving}
          class="h-8 font-mono text-[12px] sm:w-[250px]"
        />
      </div>

      <div class="flex flex-col gap-2 px-3 py-2.5 sm:flex-row sm:items-center sm:justify-between">
        <div class="flex min-w-0 flex-col gap-0.5">
          <span class="text-[12.5px] font-medium">Launch arguments</span>
          <span class="text-[11.5px] text-[var(--color-text-3)]">
            Managed by the adapter descriptor (read-only).
          </span>
        </div>
        <div
          class="flex flex-wrap items-center gap-1 sm:max-w-[250px] sm:justify-end"
          data-testid="provider-runtime-launch-args"
          aria-readonly="true"
        >
          {#if launchArguments.length > 0}
            {#each launchArguments as arg, index (index)}
              <code
                class="border-border/60 bg-muted/40 max-w-full truncate rounded border px-1.5 py-0.5 font-mono text-[11.5px] text-[var(--color-text-2)]"
                title={arg}
              >
                {arg}
              </code>
            {/each}
          {:else}
            <span class="font-mono text-[12px] text-[var(--color-text-3)]">None</span>
          {/if}
        </div>
      </div>

      {#if shadowHome}
        <div class="flex flex-col gap-1 px-3 py-2.5 sm:flex-row sm:items-center sm:justify-between">
          <div class="flex min-w-0 flex-col gap-0.5">
            <span class="text-[12.5px] font-medium">Shadow home</span>
            <span class="text-[11.5px] text-[var(--color-text-3)]">
              Isolated account home managed by Assembly.
            </span>
          </div>
          <span class="font-mono text-[12px] text-[var(--color-text-2)]">{shadowHome}</span>
        </div>
      {/if}
    </div>

    {#if dirty}
      <div class="flex items-center justify-end gap-2">
        <Button variant="ghost" size="sm" disabled={saving} onclick={handleReset}>Reset</Button>
        <Button variant="default" size="sm" disabled={saving} onclick={() => void handleSave()}>
          {#if saving}
            <WorkingSpinner size={12} />Saving…
          {:else}
            Save runtime
          {/if}
        </Button>
      </div>
    {/if}
  {:else if !loading && errorMessage}
    <p class="text-[12px] text-[var(--color-text-3)]">{errorMessage}</p>
  {/if}

  {#if runtime && errorMessage}
    <p class="text-destructive text-[12px]">{errorMessage}</p>
  {/if}
</div>
