<script lang="ts">
  /**
   * SettingsUtilityModelControls.svelte — Utility model (`helper`) section controls
   * verbatim from `mac-command-bar/SettingsDialog.svelte`, sharing state via
   * `utilityModelStore` and dynamic ACP providers from `providerDirectoryStore`.
   */
  import { providerDirectoryStore } from '@/entities/provider';
  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import { utilityModelStore } from '../model/utilityModelStore.svelte';
  import SettingsSelect from './SettingsSelect.svelte';

  interface Props {
    rowId: 'helper-route' | 'helper-vendor' | 'helper-model' | 'helper-key' | 'helper-test';
  }

  let { rowId }: Props = $props();

  const helperRouteItems = [
    { value: 'cli', label: 'Signed-in CLI' },
    { value: 'api', label: 'API key' }
  ];

  const helperVendorItems = $derived.by(() => {
    const items = new Map<string, string>();
    for (const agent of providerDirectoryStore.agentsByMachine.local ?? []) {
      items.set(agent.id, agent.name?.trim() || providerDirectoryStore.displayNameFor(agent.id));
    }
    for (const provider of providerDirectoryStore.list) {
      if (!items.has(provider.id)) {
        items.set(provider.id, provider.displayName);
      }
    }
    for (const vendorId of Object.keys(utilityModelStore.helper.modelsByVendor)) {
      if (!items.has(vendorId)) {
        items.set(vendorId, providerDirectoryStore.displayNameFor(vendorId));
      }
    }
    return [...items.entries()].map(([value, label]) => ({ value, label }));
  });

  function modelsFor(route: string, vendor: string | null): { value: string; label: string }[] {
    if (!vendor) return [];
    const provider = providerDirectoryStore.list.find((entry) => entry.id === vendor);
    const fromProvider = (provider?.models ?? []).map((model) => ({
      value: model.id,
      label: model.name || model.id
    }));
    const fromHelper = (utilityModelStore.helper.modelsByVendor[vendor] ?? []).map((id) => ({
      value: id,
      label: id
    }));
    if (route === 'cli') {
      return fromProvider.length > 0 ? fromProvider : fromHelper;
    }
    return fromHelper.length > 0 ? fromHelper : fromProvider;
  }

  const helperModelItems = $derived.by(() =>
    modelsFor(utilityModelStore.helper.route, utilityModelStore.helper.vendor)
  );

  function pickDefaultModel(route: string, vendor: string | null, current: string): string | undefined {
    const items = modelsFor(route, vendor);
    if (items.length === 0) return undefined;
    if (current && items.some((item) => item.value === current)) return current;
    return items[0].value;
  }
</script>

{#if rowId === 'helper-route'}
  <SettingsSelect
    items={helperRouteItems}
    value={utilityModelStore.helper.route}
    ariaLabel="Utility model connection"
    onChange={(value) => {
      const nextModel = pickDefaultModel(value, utilityModelStore.helper.vendor, utilityModelStore.helper.model);
      void utilityModelStore.chooseRoute(value, nextModel);
    }}
  />
{:else if rowId === 'helper-vendor'}
  <SettingsSelect
    items={helperVendorItems}
    value={utilityModelStore.helper.vendor ?? ''}
    ariaLabel="Utility model service"
    placeholder="Choose a provider…"
    onChange={(value) => {
      const nextModel = pickDefaultModel(utilityModelStore.helper.route, value, '');
      void utilityModelStore.chooseVendor(value, nextModel);
    }}
  />
{:else if rowId === 'helper-model'}
  <SettingsSelect
    items={helperModelItems}
    value={utilityModelStore.helper.model}
    ariaLabel="Utility model"
    placeholder="Choose a model…"
    onChange={(value) => void utilityModelStore.chooseModel(value)}
  />
{:else if rowId === 'helper-key'}
  {#if utilityModelStore.helper.route === 'api'}
    <div class="flex flex-col gap-1.5">
      <div class="flex items-center gap-2">
        <Input
          bind:value={utilityModelStore.helperKey}
          type="password"
          autocomplete="off"
          spellcheck="false"
          placeholder={utilityModelStore.helper.hasKey ? 'Replace the stored key' : 'Paste your key'}
          aria-label="Utility model API key"
          class="h-7 flex-1"
        />
        <Button variant="secondary" size="sm" onclick={() => void utilityModelStore.saveKey()}>
          Save
        </Button>
      </div>
      <p class="text-[12px] leading-[1.4] text-[var(--color-text-2)]">
        {utilityModelStore.helper.hasKey ? 'Key saved' : 'No key'}
      </p>
    </div>
  {:else}
    <p class="text-[12px] text-[var(--color-text-2)]">
      Your selected CLI uses its existing sign-in.
    </p>
  {/if}
{:else if rowId === 'helper-test'}
  <div class="flex flex-col items-end gap-1.5">
    <Button
      variant="secondary"
      size="sm"
      disabled={utilityModelStore.testing}
      onclick={() => void utilityModelStore.test()}
    >
      Test
    </Button>
    {#if utilityModelStore.note}
      <p class="text-right text-[12px] leading-[1.4] text-[var(--color-text-2)]">
        {utilityModelStore.note}
      </p>
    {/if}
  </div>
{/if}
