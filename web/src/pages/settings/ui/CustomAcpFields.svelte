<!--
  CustomAcpFields.svelte — Form fields for adding or editing a generic Custom ACP CLI provider
  with live V1/V2 auto-detect connection testing (`providers/probe`).
-->
<script lang="ts">
  import CheckCircle2 from '@lucide/svelte/icons/check-circle-2';
  import FlaskConical from '@lucide/svelte/icons/flask-conical';
  import AlertCircle from '@lucide/svelte/icons/alert-circle';
  import type { ProviderProbeReplyDto } from '@/shared/api';
  import { Button } from '@/shared/ui/button';
  import { Chip } from '@/shared/ui/chip';
  import { Input } from '@/shared/ui/input';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';

  interface Props {
    mode: 'add' | 'edit';
    displayName: string;
    slugId: string;
    command: string;
    argsText: string;
    envText: string;
    cliPath: string;
    probing: boolean;
    disabled: boolean;
    probeResult: ProviderProbeReplyDto | null;
    probeError: string;
    slugError?: string | null;
    onDisplayNameInput: (value: string) => void;
    onSlugInput: (value: string) => void;
    onProbe: () => void;
  }

  let {
    mode,
    displayName = $bindable(),
    slugId = $bindable(),
    command = $bindable(),
    argsText = $bindable(),
    envText = $bindable(),
    cliPath = $bindable(),
    probing,
    disabled,
    probeResult,
    probeError,
    slugError = null,
    onDisplayNameInput,
    onSlugInput,
    onProbe
  }: Props = $props();
</script>

<div class="flex flex-col gap-3" data-testid="custom-acp-fields">
  <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
    <div class="flex flex-col gap-1">
      <label for="custom-acp-name" class="text-[12px] font-medium">Display name</label>
      <Input
        id="custom-acp-name"
        value={displayName}
        oninput={(event) => onDisplayNameInput(event.currentTarget.value)}
        placeholder="e.g. Goose ACP"
        {disabled}
        class="h-8 text-[12.5px]"
      />
    </div>

    <div class="flex flex-col gap-1">
      <label for="custom-acp-slug" class="text-[12px] font-medium">Provider ID</label>
      <Input
        id="custom-acp-slug"
        value={slugId}
        oninput={(event) => onSlugInput(event.currentTarget.value)}
        placeholder="e.g. goose-acp"
        disabled={disabled || mode === 'edit'}
        class="h-8 font-mono text-[12px] {slugError ? 'border-rose-500/70' : ''}"
      />
      {#if slugError}
        <span class="text-[11px] text-rose-400">{slugError}</span>
      {:else}
        <span class="text-[11px] text-[var(--color-text-3)]">
          Lowercase letters, digits, hyphens, or underscores.
        </span>
      {/if}
    </div>
  </div>

  <div class="flex flex-col gap-1">
    <label for="custom-acp-command" class="text-[12px] font-medium">Executable command</label>
    <Input
      id="custom-acp-command"
      bind:value={command}
      placeholder="e.g. /usr/local/bin/my-agent-acp or npx"
      {disabled}
      class="h-8 font-mono text-[12px]"
    />
  </div>

  <div class="flex flex-col gap-1">
    <label for="custom-acp-args" class="text-[12px] font-medium">Arguments</label>
    <Input
      id="custom-acp-args"
      bind:value={argsText}
      placeholder="e.g. acp --stdio"
      {disabled}
      class="h-8 font-mono text-[12px]"
    />
  </div>

  <div class="flex flex-col gap-1">
    <label for="custom-acp-env" class="text-[12px] font-medium">
      Environment variables <span class="font-normal text-[var(--color-text-3)]">(optional, KEY=value per line)</span>
    </label>
    <textarea
      id="custom-acp-env"
      bind:value={envText}
      rows={3}
      placeholder="MY_AGENT_HOME=/path/to/profile"
      {disabled}
      class="border-input bg-background placeholder:text-muted-foreground focus-visible:ring-ring/50 rounded-md border px-2.5 py-1.5 font-mono text-[12px] outline-none focus-visible:ring-2"
    ></textarea>
  </div>

  <div class="flex flex-col gap-1">
    <label for="custom-acp-cli" class="text-[12px] font-medium">
      CLI path <span class="font-normal text-[var(--color-text-3)]">(optional)</span>
    </label>
    <Input
      id="custom-acp-cli"
      bind:value={cliPath}
      placeholder="Optional underlying CLI path"
      {disabled}
      class="h-8 font-mono text-[12px]"
    />
  </div>

  <!-- Live ACP V1/V2 probe -->
  <div class="border-border/70 bg-muted/25 flex flex-col gap-2 rounded-lg border p-3">
    <div class="flex items-center justify-between gap-2">
      <div class="flex flex-col">
        <span class="text-[12px] font-medium">ACP handshake test</span>
        <span class="text-[11px] text-[var(--color-text-3)]">
          Auto-detects ACP V1 or V2, adapter metadata, models, and auth methods.
        </span>
      </div>
      <Button
        variant="secondary"
        size="sm"
        disabled={disabled || probing || !command.trim()}
        onclick={onProbe}
        data-testid="probe-custom-acp-btn"
      >
        {#if probing}
          <WorkingSpinner size={12} />Testing…
        {:else}
          <FlaskConical class="size-3.5" aria-hidden="true" />Test connection
        {/if}
      </Button>
    </div>

    {#if probeResult?.ok}
      <div class="flex flex-col gap-1.5 pt-1" data-testid="probe-custom-acp-result">
        <div class="flex flex-wrap items-center gap-1.5">
          <CheckCircle2 class="size-3.5 text-emerald-400" aria-hidden="true" />
          <Chip tone="good" class="text-[11px]" data-testid="probe-protocol-badge">
            ACP V{probeResult.protocolVersion ?? 2}
          </Chip>
          {#if probeResult.adapterName}
            <span class="font-mono text-[11.5px] text-[var(--color-text-2)]">
              {probeResult.adapterName}{probeResult.adapterVersion ? ` ${probeResult.adapterVersion}` : ''}
            </span>
          {/if}
          {#if probeResult.authRequired}
            <Chip tone="attention" class="text-[11px]">Sign-in required</Chip>
          {/if}
        </div>
        {#if (probeResult.models?.length ?? 0) > 0}
          <div class="flex flex-wrap items-center gap-1">
            <span class="text-[11px] text-[var(--color-text-3)]">Models:</span>
            {#each probeResult.models ?? [] as model (model)}
              <Chip tone="neutral" class="text-[10.5px]">{model}</Chip>
            {/each}
          </div>
        {/if}
        {#if (probeResult.authMethods?.length ?? 0) > 0}
          <span class="text-[11px] text-[var(--color-text-3)]">
            Auth methods: {(probeResult.authMethods ?? []).join(', ')}
          </span>
        {/if}
      </div>
    {:else if probeError || (probeResult && !probeResult.ok)}
      <div class="flex items-start gap-1.5 pt-1 text-[12px] text-rose-400" data-testid="probe-custom-acp-error">
        <AlertCircle class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
        <span>{probeError || probeResult?.error || 'Connection test failed.'}</span>
      </div>
    {/if}
  </div>
</div>
