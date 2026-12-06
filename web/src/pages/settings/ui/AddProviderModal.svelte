<!--
  AddProviderModal.svelte — Add or Edit modal for Custom ACP CLI (V1/V2 auto-detect) and
  OpenAI-Compatible API Key providers, scoped to any connected machine (`This Mac` or remote).
  Cancels all in-flight probes/model-discovery/reads on close, tab switch, or machine switch.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import KeyRound from '@lucide/svelte/icons/key-round';
  import Terminal from '@lucide/svelte/icons/terminal';
  import { providerOpsStore } from '@/entities/provider';
  import {
    addCustomProvider,
    discoverProviderModels,
    isSocketAbort,
    probeCustomProvider,
    readProviderRuntime,
    updateCustomProvider,
    type ProviderProbeReplyDto
  } from '@/shared/api';
  import { presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import * as Dialog from '@/shared/ui/dialog';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    buildProviderSubmitPayload,
    createDefaultModalFields,
    createStaleGuard,
    findOpenAiPreset,
    modalFieldsFromRuntime,
    parseArgsText,
    parseEnvLines,
    toProviderSlug,
    validateOpenAiBaseUrl,
    validateReservedProviderId,
    type OpenAiPresetId,
    type ProviderModalFields
  } from '../model/customProviderForm';
  import CustomAcpFields from './CustomAcpFields.svelte';
  import OpenAiProviderFields from './OpenAiProviderFields.svelte';

  export interface TargetMachineOption {
    catalogKey: string;
    label: string;
    engineMachine: string;
  }

  export interface EditProviderRequest {
    machine: string;
    catalogKey: string;
    machineLabel: string;
    providerId: string;
    origin: 'custom' | 'openai';
    focusKey: boolean;
  }

  interface Props {
    open: boolean;
    machines: readonly TargetMachineOption[];
    editing: EditProviderRequest | null;
    onClose: () => void;
    onSaved: (catalogKey: string, engineMachine: string, providerId: string) => void;
  }

  let { open, machines, editing, onClose, onSaved }: Props = $props();

  const asyncGuard = createStaleGuard();
  const saveGuard = createStaleGuard();

  let activeTab = $state<'custom' | 'openai'>('custom');
  let selectedCatalogKey = $state('local');
  let loadingEdit = $state(false);
  let editRevision = $state('');
  let slugTouched = $state(false);
  let nameTouched = $state(false);
  let fields = $state<ProviderModalFields>(createDefaultModalFields());
  let probing = $state(false);
  let probeResult = $state<ProviderProbeReplyDto | null>(null);
  let probeError = $state('');
  let discovering = $state(false);
  let discoverError = $state('');
  let discoverNote = $state('');
  let saving = $state(false);
  let formError = $state('');

  const mode = $derived<'add' | 'edit'>(editing ? 'edit' : 'add');
  const slugError = $derived(
    mode === 'add' ? validateReservedProviderId(fields.slugId, providerOpsStore.reservedProviderIds) : null
  );
  const selectedMachine = $derived(
    machines.find((m) => m.catalogKey === selectedCatalogKey) ?? machines[0] ?? null
  );
  const effectiveEngineMachine = $derived(
    editing ? editing.machine : (selectedMachine?.engineMachine ?? '')
  );
  const effectiveCatalogKey = $derived(
    editing ? editing.catalogKey : (selectedMachine?.catalogKey ?? 'local')
  );

  function clearAsyncFeedback(): void {
    asyncGuard.invalidate();
    probing = false;
    probeResult = null;
    probeError = '';
    discovering = false;
    discoverError = '';
    discoverNote = '';
    formError = '';
  }

  function resetAll(): void {
    clearAsyncFeedback();
    saveGuard.invalidate();
    loadingEdit = false;
    editRevision = '';
    slugTouched = false;
    nameTouched = false;
    fields = createDefaultModalFields();
    saving = false;
  }

  $effect(() => {
    const isOpen = open;
    const currentEdit = editing;
    const availableMachines = machines;
    untrack(() => {
      resetAll();
      if (!isOpen) return;
      if (currentEdit) {
        activeTab = currentEdit.origin;
        selectedCatalogKey = currentEdit.catalogKey;
        fields.slugId = currentEdit.providerId;
        void loadEditRecord(currentEdit);
      } else {
        activeTab = 'custom';
        selectedCatalogKey = availableMachines[0]?.catalogKey ?? 'local';
      }
    });
  });

  $effect(() =>
    untrack(() => () => {
      asyncGuard.invalidate();
      saveGuard.invalidate();
    })
  );

  async function loadEditRecord(target: EditProviderRequest): Promise<void> {
    const { generation, signal } = asyncGuard.begin();
    loadingEdit = true;
    formError = '';
    try {
      const data = await readProviderRuntime(
        { machine: target.machine, provider: target.providerId },
        { signal }
      );
      if (!asyncGuard.isCurrent(generation, signal)) return;
      editRevision = data.revision;
      const hydrated = modalFieldsFromRuntime(data, target.providerId);
      activeTab = hydrated.tab;
      fields = hydrated.fields;
    } catch (error) {
      if (asyncGuard.isCurrent(generation, signal) && !isSocketAbort(error)) {
        formError = presentError(error).summary;
      }
    } finally {
      if (asyncGuard.isCurrent(generation, signal)) loadingEdit = false;
    }
  }

  function handleMachineChange(nextCatalogKey: string): void {
    if (selectedCatalogKey === nextCatalogKey) return;
    selectedCatalogKey = nextCatalogKey;
    clearAsyncFeedback();
  }

  function handleTabChange(nextTab: 'custom' | 'openai'): void {
    if (mode === 'edit' || activeTab === nextTab) return;
    activeTab = nextTab;
    clearAsyncFeedback();
    if (nextTab === 'openai' && !nameTouched && !fields.displayName.trim()) {
      const selected = findOpenAiPreset(fields.preset);
      fields.displayName = selected.defaultDisplayName;
      if (!slugTouched) fields.slugId = toProviderSlug(selected.defaultDisplayName);
    }
  }

  function handleDisplayNameInput(value: string): void {
    fields.displayName = value;
    nameTouched = value.trim().length > 0;
    if (mode === 'add' && !slugTouched) fields.slugId = toProviderSlug(value);
  }

  function handleSlugInput(value: string): void {
    fields.slugId = value;
    slugTouched = value.trim().length > 0;
  }

  function handleSelectPreset(presetId: OpenAiPresetId): void {
    const selected = findOpenAiPreset(presetId);
    fields.preset = presetId;
    if (selected.baseUrl) fields.baseUrl = selected.baseUrl;
    fields.requiresKey = selected.requiresKey;
    discoverError = '';
    discoverNote = '';
    if (mode === 'add' && !nameTouched && selected.defaultDisplayName) {
      fields.displayName = selected.defaultDisplayName;
      if (!slugTouched) fields.slugId = toProviderSlug(selected.defaultDisplayName);
    }
  }

  async function handleProbe(): Promise<void> {
    if (!effectiveEngineMachine || !fields.command.trim()) return;
    const parsedEnv = parseEnvLines(fields.envText);
    if (parsedEnv.error) {
      probeError = parsedEnv.error;
      return;
    }
    const { generation, signal } = asyncGuard.begin();
    probing = true;
    probeResult = null;
    probeError = '';
    try {
      const result = await probeCustomProvider(
        {
          machine: effectiveEngineMachine,
          command: fields.command.trim(),
          args: parseArgsText(fields.argsText),
          env: Object.keys(parsedEnv.env).length > 0 ? parsedEnv.env : undefined
        },
        { signal }
      );
      if (!asyncGuard.isCurrent(generation, signal)) return;
      probeResult = result;
      if (result.ok && result.protocolVersion) fields.detectedProtocol = result.protocolVersion;
    } catch (error) {
      if (asyncGuard.isCurrent(generation, signal) && !isSocketAbort(error)) {
        probeError = presentError(error).summary;
      }
    } finally {
      if (asyncGuard.isCurrent(generation, signal)) probing = false;
    }
  }

  async function handleDiscoverModels(): Promise<void> {
    if (!effectiveEngineMachine || !fields.baseUrl.trim()) return;
    const urlError = validateOpenAiBaseUrl(fields.baseUrl);
    if (urlError) {
      discoverError = urlError;
      discoverNote = '';
      return;
    }
    const { generation, signal } = asyncGuard.begin();
    discovering = true;
    discoverError = '';
    discoverNote = '';
    try {
      const reply = await discoverProviderModels(
        {
          machine: effectiveEngineMachine,
          baseUrl: fields.baseUrl.trim(),
          apiKey: fields.apiKey.trim() || null,
          existingProvider:
            mode === 'edit' && !fields.apiKey.trim() && !fields.clearKey ? fields.slugId : null
        },
        { signal }
      );
      if (!asyncGuard.isCurrent(generation, signal)) return;
      fields.baseUrl = reply.normalizedBaseUrl;
      const merged = [...fields.models];
      for (const id of reply.models) {
        if (!merged.includes(id)) merged.push(id);
      }
      fields.models = merged;
      if (!fields.defaultModel && merged.length > 0) fields.defaultModel = merged[0];
      discoverNote =
        reply.models.length > 0
          ? `Found ${reply.models.length} model${reply.models.length === 1 ? '' : 's'}.`
          : 'Connected, but endpoint returned no models. Add model IDs manually.';
    } catch (error) {
      if (asyncGuard.isCurrent(generation, signal) && !isSocketAbort(error)) {
        discoverError = presentError(error).summary;
      }
    } finally {
      if (asyncGuard.isCurrent(generation, signal)) discovering = false;
    }
  }

  async function handleSave(): Promise<void> {
    if (saving || loadingEdit || !effectiveEngineMachine) return;
    formError = '';
    const built = buildProviderSubmitPayload({
      mode,
      origin: activeTab,
      machine: effectiveEngineMachine,
      revision: editRevision,
      protocolVersion: fields.detectedProtocol,
      reservedProviderIds: providerOpsStore.reservedProviderIds,
      ...fields
    });
    if (!built.ok) {
      formError = built.error;
      return;
    }
    const { generation, signal } = saveGuard.begin();
    saving = true;
    try {
      const reply =
        built.kind === 'add'
          ? await addCustomProvider(built.payload, { signal })
          : await updateCustomProvider(built.payload, { signal });
      if (!saveGuard.isCurrent(generation, signal)) return;
      onSaved(effectiveCatalogKey, effectiveEngineMachine, reply.provider);
      onClose();
    } catch (error) {
      if (saveGuard.isCurrent(generation, signal) && !isSocketAbort(error)) {
        formError = presentError(error).summary;
      }
    } finally {
      if (saveGuard.isCurrent(generation, signal)) saving = false;
    }
  }
</script>

<Dialog.Root
  {open}
  onOpenChange={(next) => {
    if (!next) {
      asyncGuard.invalidate();
      saveGuard.invalidate();
      onClose();
    }
  }}
>
  <Dialog.Content
    class="max-h-[85vh] overflow-y-auto sm:max-w-[540px]"
    data-occludes-chat=""
    data-testid="add-provider-modal"
  >
    <Dialog.Header>
      <Dialog.Title>
        {#if mode === 'edit'}
          {editing?.focusKey ? `API key · ${fields.displayName || editing.providerId}` : `Edit ${fields.displayName || editing?.providerId}`}
        {:else}
          Add provider
        {/if}
      </Dialog.Title>
      <Dialog.Description>
        {#if mode === 'edit'}
          Configured on {editing?.machineLabel}.
        {:else}
          Connect any ACP-compatible CLI (V1 or V2) or an OpenAI-compatible API endpoint.
        {/if}
      </Dialog.Description>
    </Dialog.Header>

    {#if loadingEdit}
      <div class="flex items-center gap-2 py-6 text-[13px] text-[var(--color-text-2)]">
        <WorkingSpinner size={14} />Loading provider configuration…
      </div>
    {:else}
      <div class="flex flex-col gap-3.5">
        {#if mode === 'add' && machines.length > 1}
          <div class="flex items-center justify-between gap-2">
            <label for="provider-target-machine" class="text-[12px] font-medium">Target machine</label>
            <select
              id="provider-target-machine"
              value={selectedCatalogKey}
              onchange={(event) => handleMachineChange(event.currentTarget.value)}
              disabled={saving}
              class="border-input bg-background h-8 rounded-md border px-2.5 text-[12.5px]"
              data-testid="add-provider-machine-select"
            >
              {#each machines as m (m.catalogKey)}
                <option value={m.catalogKey}>{m.label}</option>
              {/each}
            </select>
          </div>
        {/if}

        {#if mode === 'add'}
          <div class="border-border/70 bg-muted/30 grid grid-cols-2 gap-1 rounded-lg border p-1">
            <button
              type="button"
              class="flex items-center justify-center gap-1.5 rounded-md px-2.5 py-1.5 text-[12.5px] font-medium transition-colors {activeTab ===
              'custom'
                ? 'bg-background text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground'}"
              onclick={() => handleTabChange('custom')}
              data-testid="add-provider-tab-custom"
            >
              <Terminal class="size-3.5" aria-hidden="true" />
              Custom ACP CLI
            </button>
            <button
              type="button"
              class="flex items-center justify-center gap-1.5 rounded-md px-2.5 py-1.5 text-[12.5px] font-medium transition-colors {activeTab ===
              'openai'
                ? 'bg-background text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground'}"
              onclick={() => handleTabChange('openai')}
              data-testid="add-provider-tab-openai"
            >
              <KeyRound class="size-3.5" aria-hidden="true" />
              OpenAI-Compatible API Key
            </button>
          </div>
        {/if}

        {#if activeTab === 'custom'}
          <CustomAcpFields
            {mode}
            bind:displayName={fields.displayName}
            bind:slugId={fields.slugId}
            bind:command={fields.command}
            bind:argsText={fields.argsText}
            bind:envText={fields.envText}
            bind:cliPath={fields.cliPath}
            {probing}
            disabled={saving}
            {probeResult}
            {probeError}
            {slugError}
            onDisplayNameInput={handleDisplayNameInput}
            onSlugInput={handleSlugInput}
            onProbe={() => void handleProbe()}
          />
        {:else}
          <OpenAiProviderFields
            {mode}
            preset={fields.preset}
            bind:displayName={fields.displayName}
            bind:slugId={fields.slugId}
            bind:baseUrl={fields.baseUrl}
            bind:apiKey={fields.apiKey}
            hasStoredKey={fields.hasStoredKey}
            clearKey={fields.clearKey}
            bind:requiresKey={fields.requiresKey}
            models={fields.models}
            bind:defaultModel={fields.defaultModel}
            {discovering}
            {discoverError}
            {discoverNote}
            disabled={saving}
            focusKey={Boolean(editing?.focusKey)}
            {slugError}
            onSelectPreset={handleSelectPreset}
            onDisplayNameInput={handleDisplayNameInput}
            onSlugInput={handleSlugInput}
            onDiscoverModels={() => void handleDiscoverModels()}
            onAddModel={(modelId) => {
              if (!fields.models.includes(modelId)) fields.models = [...fields.models, modelId];
              if (!fields.defaultModel) fields.defaultModel = modelId;
            }}
            onRemoveModel={(modelId) => {
              fields.models = fields.models.filter((m) => m !== modelId);
              if (fields.defaultModel === modelId) fields.defaultModel = fields.models[0] ?? '';
            }}
            onToggleClearKey={() => {
              fields.clearKey = !fields.clearKey;
              if (fields.clearKey) fields.apiKey = '';
            }}
          />
        {/if}

        {#if formError}
          <p class="text-[12px] text-rose-400" data-testid="add-provider-error">{formError}</p>
        {/if}
      </div>
    {/if}

    <Dialog.Footer>
      <Button variant="ghost" size="sm" disabled={saving} onclick={onClose}>Cancel</Button>
      <Button
        variant="default"
        size="sm"
        disabled={saving || loadingEdit || !effectiveEngineMachine || Boolean(slugError)}
        onclick={() => void handleSave()}
        data-testid="add-provider-save-btn"
      >
        {#if saving}
          <WorkingSpinner size={12} />Saving…
        {:else if mode === 'edit'}
          Save changes
        {:else}
          Add provider
        {/if}
      </Button>
    </Dialog.Footer>
  </Dialog.Content>
</Dialog.Root>
