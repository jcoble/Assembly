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
  }

  let { machine, provider, providerName }: Props = $props();

  const readScope = createAbortScope();
  const saveScope = createAbortScope();

  let runtime = $state<ProviderRuntimeDto | null>(null);
  let loading = $state(false);
  let saving = $state(false);
  let binaryPath = $state('');
  let configHome = $state('');
  let launchArgsText = $state('');
  let errorMessage = $state('');
  let savedNote = $state('');

  const targetKey = $derived(`${machine}::${provider}`);

  const originalBinary = $derived(runtime?.settings.binaryPath ?? '');
  const originalConfigHome = $derived(runtime?.settings.configHome ?? '');
  const shadowHome = $derived(runtime?.settings.shadowHome ?? '');
  const originalLaunchArgs = $derived((runtime?.settings.launchArguments ?? []).join(' '));
  const hasCustomBinary = $derived(Boolean(originalBinary.trim()));

  const dirty = $derived(
    runtime !== null &&
      (binaryPath.trim() !== originalBinary ||
        configHome.trim() !== originalConfigHome ||
        launchArgsText.trim() !== originalLaunchArgs)
  );

  $effect(() => {
    void targetKey;
    const targetMachine = machine;
    const targetProvider = provider;
    if (!targetMachine || !targetProvider) return;
    return untrack(() => {
      runtime = null;
      binaryPath = '';
      configHome = '';
      launchArgsText = '';
      errorMessage = '';
      savedNote = '';
      void loadRuntime(targetMachine, targetProvider);
      return subscribeProviderRuntime(targetMachine, () => {
        if (!dirty && !saving) {
          void loadRuntime(targetMachine, targetProvider);
        }
      });
    });
  });

  $effect(() =>
    untrack(() => () => {
      readScope.dispose();
      saveScope.dispose();
    })
  );

  async function loadRuntime(targetMachine: string, targetProvider: string): Promise<void> {
    const signal = readScope.next();
    loading = true;
    errorMessage = '';
    try {
      const data = await readProviderRuntime(
        { machine: targetMachine, provider: targetProvider },
        { signal, key: `providers:runtime:${targetMachine}:${targetProvider}` }
      );
      if (signal.aborted) return;
      runtime = data;
      binaryPath = data.settings.binaryPath ?? '';
      configHome = data.settings.configHome ?? '';
      launchArgsText = (data.settings.launchArguments ?? []).join(' ');
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) loading = false;
    }
  }

  function handleReset(): void {
    binaryPath = originalBinary;
    configHome = originalConfigHome;
    launchArgsText = originalLaunchArgs;
    errorMessage = '';
    savedNote = '';
  }

  async function handleSave(): Promise<void> {
    if (!runtime || saving || !dirty) return;
    const signal = saveScope.next();
    saving = true;
    errorMessage = '';
    savedNote = '';
    try {
      const nextBinary = binaryPath.trim() || null;
      const nextHome = configHome.trim() || null;
      const nextLaunchArgs = launchArgsText
        .trim()
        .split(/\s+/)
        .filter((part) => part.length > 0);
      const saved = await saveProviderRuntime(
        {
          machine,
          provider,
          expectedRevision: runtime.revision,
          settings: {
            binaryPath: nextBinary,
            configHome: nextHome,
            shadowHome: runtime.settings.shadowHome ?? null,
            launchArguments: nextLaunchArgs
          }
        },
        { signal }
      );
      if (signal.aborted) return;
      runtime = saved;
      binaryPath = saved.settings.binaryPath ?? '';
      configHome = saved.settings.configHome ?? '';
      launchArgsText = (saved.settings.launchArguments ?? []).join(' ');
      savedNote = 'Saved';
    } catch (error) {
      if (!signal.aborted && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted) saving = false;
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
          <div class="flex items-center gap-2">
            <label for={`binary-${provider}`} class="text-[12.5px] font-medium">Binary path</label>
            {#if hasCustomBinary}
              <span class="rounded bg-secondary px-1.5 py-0.5 text-[10.5px] text-[var(--color-text-2)]">
                Custom binary · manual updates
              </span>
            {/if}
          </div>
          <span class="text-[11.5px] text-[var(--color-text-3)]">
            Executable used for {providerName} on this machine.
          </span>
        </div>
        <Input
          id={`binary-${provider}`}
          bind:value={binaryPath}
          placeholder="Auto-detected on PATH"
          disabled={saving}
          class="h-8 font-mono text-[12px] sm:w-[250px]"
        />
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
          <label for={`args-${provider}`} class="text-[12.5px] font-medium">Launch arguments</label>
          <span class="text-[11.5px] text-[var(--color-text-3)]">
            Extra space-separated flags passed on session start.
          </span>
        </div>
        <Input
          id={`args-${provider}`}
          bind:value={launchArgsText}
          placeholder="None"
          disabled={saving}
          class="h-8 font-mono text-[12px] sm:w-[250px]"
        />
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
