<!--
  OpenAiProviderFields.svelte — Form fields for adding or editing an OpenAI-compatible API key
  provider (OpenRouter, OpenScale, Ollama, Custom URL) with live `/v1/models` discovery.
-->
<script lang="ts">
  import Plus from '@lucide/svelte/icons/plus';
  import RefreshCw from '@lucide/svelte/icons/refresh-cw';
  import X from '@lucide/svelte/icons/x';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { Input } from '@/shared/ui/input';
  import { Switch } from '@/shared/ui/switch';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import {
    OPENAI_PRESETS,
    validateOpenAiBaseUrl,
    type OpenAiPresetId
  } from '../model/customProviderForm';

  interface Props {
    mode: 'add' | 'edit';
    preset: OpenAiPresetId;
    displayName: string;
    slugId: string;
    baseUrl: string;
    apiKey: string;
    hasStoredKey: boolean;
    clearKey: boolean;
    requiresKey: boolean;
    models: string[];
    defaultModel: string;
    discovering: boolean;
    discoverError: string;
    discoverNote: string;
    disabled: boolean;
    focusKey: boolean;
    slugError?: string | null;
    onSelectPreset: (presetId: OpenAiPresetId) => void;
    onDisplayNameInput: (value: string) => void;
    onSlugInput: (value: string) => void;
    onDiscoverModels: () => void;
    onAddModel: (modelId: string) => void;
    onRemoveModel: (modelId: string) => void;
    onToggleClearKey: () => void;
  }

  let {
    mode,
    preset,
    displayName = $bindable(),
    slugId = $bindable(),
    baseUrl = $bindable(),
    apiKey = $bindable(),
    hasStoredKey,
    clearKey,
    requiresKey = $bindable(),
    models,
    defaultModel = $bindable(),
    discovering,
    discoverError,
    discoverNote,
    disabled,
    focusKey,
    slugError = null,
    onSelectPreset,
    onDisplayNameInput,
    onSlugInput,
    onDiscoverModels,
    onAddModel,
    onRemoveModel,
    onToggleClearKey
  }: Props = $props();

  let newModelInput = $state('');
  let keyInputRef = $state<HTMLInputElement | null>(null);
  const baseUrlError = $derived(baseUrl.trim() ? validateOpenAiBaseUrl(baseUrl) : null);

  $effect(() => {
    if (focusKey && keyInputRef) {
      keyInputRef.focus();
    }
  });

  function submitNewModel(): void {
    const trimmed = newModelInput.trim();
    if (!trimmed) return;
    onAddModel(trimmed);
    newModelInput = '';
  }
</script>

<div class="flex flex-col gap-3" data-testid="openai-provider-fields">
  <div class="border-border/70 bg-muted/30 rounded-lg border px-3 py-2 text-[12px] leading-[1.45] text-[var(--color-text-2)]">
    OpenAI-compatible API keys only (OpenRouter, OpenScale, Ollama, Custom URL). Subscription providers remain default.
  </div>

  <!-- Presets -->
  <div class="flex flex-col gap-1.5">
    <span class="text-[12px] font-medium">Preset</span>
    <div class="flex flex-wrap gap-1.5">
      {#each OPENAI_PRESETS as item (item.id)}
        <Button
          variant={preset === item.id ? 'default' : 'secondary'}
          size="xs"
          {disabled}
          onclick={() => onSelectPreset(item.id)}
          data-testid={`openai-preset-${item.id}`}
        >
          {item.label}
        </Button>
      {/each}
    </div>
  </div>

  <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
    <div class="flex flex-col gap-1">
      <label for="openai-name" class="text-[12px] font-medium">Display name</label>
      <Input
        id="openai-name"
        value={displayName}
        oninput={(event) => onDisplayNameInput(event.currentTarget.value)}
        placeholder="e.g. OpenRouter"
        {disabled}
        class="h-8 text-[12.5px]"
      />
    </div>

    <div class="flex flex-col gap-1">
      <label for="openai-slug" class="text-[12px] font-medium">Provider ID</label>
      <Input
        id="openai-slug"
        value={slugId}
        oninput={(event) => onSlugInput(event.currentTarget.value)}
        placeholder="e.g. openrouter"
        disabled={disabled || mode === 'edit'}
        class="h-8 font-mono text-[12px] {slugError ? 'border-rose-500/70' : ''}"
      />
      {#if slugError}
        <span class="text-[11px] text-rose-400">{slugError}</span>
      {/if}
    </div>
  </div>

  <div class="flex flex-col gap-1">
    <label for="openai-base-url" class="text-[12px] font-medium">Base URL</label>
    <Input
      id="openai-base-url"
      bind:value={baseUrl}
      placeholder="https://openrouter.ai/api/v1"
      {disabled}
      class="h-8 font-mono text-[12px]"
    />
    {#if baseUrlError}
      <p class="text-[11.5px] text-rose-400" data-testid="openai-base-url-error">{baseUrlError}</p>
    {/if}
  </div>

  <!-- API Key -->
  <div class="flex flex-col gap-1.5">
    <div class="flex items-center justify-between gap-2">
      <label for="openai-api-key" class="text-[12px] font-medium">API key</label>
      <div class="flex items-center gap-2">
        <span class="text-[11px] text-[var(--color-text-3)]">Requires key</span>
        <Switch
          checked={requiresKey}
          aria-label="Requires API key"
          onCheckedChange={(checked) => (requiresKey = checked)}
        />
      </div>
    </div>

    <div class="flex items-center gap-2">
      <Input
        bind:ref={keyInputRef}
        id="openai-api-key"
        type="password"
        autocomplete="off"
        bind:value={apiKey}
        disabled={disabled || clearKey}
        placeholder={mode === 'edit' && hasStoredKey
          ? clearKey
            ? 'Key will be cleared on save'
            : 'Stored (leave blank to keep)'
          : requiresKey
            ? 'sk-...'
            : 'Optional for local Ollama / vLLM'}
        class="h-8 flex-1 font-mono text-[12px]"
      />
      {#if mode === 'edit' && hasStoredKey}
        <Button
          variant={clearKey ? 'destructive' : 'secondary'}
          size="sm"
          {disabled}
          onclick={onToggleClearKey}
          data-testid="openai-clear-key-btn"
        >
          {clearKey ? 'Keep key' : 'Clear key'}
        </Button>
      {/if}
    </div>
    <span class="text-[11px] text-[var(--color-text-3)]">
      Stored in the host secret store (never written to agents.json or SQLite).
    </span>
  </div>

  <!-- Models discovery & tags -->
  <div class="border-border/70 bg-muted/25 flex flex-col gap-2.5 rounded-lg border p-3">
    <div class="flex items-center justify-between gap-2">
      <div class="flex flex-col">
        <span class="text-[12px] font-medium">Models</span>
        <span class="text-[11px] text-[var(--color-text-3)]">
          Fetch from <code class="font-mono">/v1/models</code> or add model IDs manually.
        </span>
      </div>
      <Button
        variant="secondary"
        size="sm"
        disabled={disabled || discovering || !baseUrl.trim() || baseUrlError !== null}
        onclick={onDiscoverModels}
        data-testid="openai-fetch-models-btn"
      >
        {#if discovering}
          <WorkingSpinner size={12} />Fetching…
        {:else}
          <RefreshCw class="size-3.5" aria-hidden="true" />Fetch models
        {/if}
      </Button>
    </div>

    {#if discoverNote}
      <span class="text-[11.5px] text-emerald-400">{discoverNote}</span>
    {/if}
    {#if discoverError}
      <span class="text-[11.5px] text-rose-400">{discoverError}</span>
    {/if}

    <div class="flex items-center gap-1.5">
      <Input
        bind:value={newModelInput}
        placeholder="Add model ID (e.g. openai/gpt-4o-mini)"
        {disabled}
        onkeydown={(event) => {
          if (event.key === 'Enter') {
            event.preventDefault();
            submitNewModel();
          }
        }}
        class="h-7 flex-1 font-mono text-[12px]"
      />
      <Button
        variant="secondary"
        size="xs"
        disabled={disabled || !newModelInput.trim()}
        onclick={submitNewModel}
      >
        <Plus class="size-3" aria-hidden="true" />Add
      </Button>
    </div>

    {#if models.length > 0}
      <div class="flex max-h-[120px] flex-wrap gap-1.5 overflow-y-auto pt-0.5">
        {#each models as model (model)}
          <Chip
            tone={defaultModel === model ? 'good' : 'neutral'}
            class="gap-1 pr-1 text-[11px]"
          >
            <button
              type="button"
              class="max-w-[200px] truncate text-left"
              title={defaultModel === model ? 'Default model' : 'Click to set as default'}
              onclick={() => (defaultModel = model)}
            >
              {model}
            </button>
            <button
              type="button"
              class="text-muted-foreground hover:text-foreground inline-flex size-3.5 items-center justify-center rounded-full"
              aria-label={`Remove ${model}`}
              onclick={() => onRemoveModel(model)}
            >
              <X class="size-2.5" aria-hidden="true" />
            </button>
          </Chip>
        {/each}
      </div>
      <div class="flex items-center justify-between gap-2 pt-1">
        <label for="openai-default-model" class="text-[11.5px] text-[var(--color-text-3)]">
          Default model
        </label>
        <select
          id="openai-default-model"
          bind:value={defaultModel}
          {disabled}
          class="border-input bg-background h-7 max-w-[260px] rounded-md border px-2 font-mono text-[11.5px]"
        >
          {#each models as model (model)}
            <option value={model}>{model}</option>
          {/each}
        </select>
      </div>
    {/if}
  </div>
</div>
