<!--
  AddMachineModal.svelte — Centered T3-inspired SSH machine setup modal backed by
  `.NET` `sshHosts/list`, `sshHosts/target` (`ssh -G`), `machines/set`, and `machines/connect`.
  Supports searchable ~/.ssh/config + known_hosts quick-pick with ⌘1..⌘9 shortcuts and
  auto-filled user/host/port, tucking Assembly port & token file inside Advanced ▸.
-->
<script lang="ts">
  import { untrack } from 'svelte';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import Search from '@lucide/svelte/icons/search';
  import Terminal from '@lucide/svelte/icons/terminal';
  import { isMachineConnected, machineDirectoryStore } from '@/entities/machine';
  import {
    connectMachine,
    fetchSshHosts,
    isSocketAbort,
    resolveSshTarget,
    saveMachine,
    type SshHostDto,
    type SshTargetDto
  } from '@/shared/api';
  import { createAbortScope, presentError } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import * as Dialog from '@/shared/ui/dialog';
  import { Input } from '@/shared/ui/input';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { addMachineModalStore } from '../model/addMachineModalStore.svelte';
  import {
    buildSaveMachineArgs,
    DEFAULT_REMOTE_PORT,
    DEFAULT_REMOTE_TOKEN_FILE,
    type RemoteMachineDraft
  } from '../model/remoteMachineEdits';

  const listScope = createAbortScope();
  const resolveScope = createAbortScope();
  const saveScope = createAbortScope();

  let sshHosts = $state<SshHostDto[]>([]);
  let loadingHosts = $state(false);
  let resolvingHost = $state<string | null>(null);
  let resolvedTarget = $state<SshTargetDto | null>(null);
  let dropdownOpen = $state(false);
  let showAdvanced = $state(false);
  let saving = $state(false);
  let statusMessage = $state('');
  let errorMessage = $state('');
  let sessionGeneration = 0;

  let draft = $state<RemoteMachineDraft>({
    name: '',
    ssh: '',
    port: '',
    tokenFile: ''
  });

  const open = $derived(addMachineModalStore.isOpen);
  const editingName = $derived(addMachineModalStore.editingName);

  const savedNames = $derived(
    machineDirectoryStore.list
      .filter((m) => !m.local && m.kind !== 'local' && Boolean(m.name))
      .map((m) => m.name)
  );

  const filteredHosts = $derived.by(() => {
    const query = draft.ssh.trim().toLowerCase();
    const list = query
      ? sshHosts.filter(
          (entry) =>
            entry.host.toLowerCase().includes(query) ||
            (entry.hostName ?? '').toLowerCase().includes(query)
        )
      : sshHosts;
    return list.slice(0, 9);
  });

  function cancelPendingOperations(): void {
    sessionGeneration += 1;
    listScope.next();
    resolveScope.next();
    saveScope.next();
    loadingHosts = false;
    resolvingHost = null;
    saving = false;
    statusMessage = '';
    errorMessage = '';
  }

  function closeModal(): void {
    cancelPendingOperations();
    addMachineModalStore.close();
  }

  $effect(() => {
    const isOpen = open;
    const edit = editingName;
    untrack(() => {
      cancelPendingOperations();
      resolvedTarget = null;
      if (!isOpen) {
        dropdownOpen = false;
        return;
      }
      showAdvanced = false;
      if (edit) {
        const existing = machineDirectoryStore.getByName(edit);
        draft = {
          name: edit,
          ssh: existing?.ssh ?? '',
          port: existing?.port ? String(existing.port) : '',
          tokenFile: existing?.tokenFile ?? ''
        };
        dropdownOpen = false;
      } else {
        draft = { name: '', ssh: '', port: '', tokenFile: '' };
        dropdownOpen = true;
        void loadSshHosts(sessionGeneration);
      }
    });
  });

  $effect(() =>
    untrack(() => () => {
      sessionGeneration += 1;
      listScope.dispose();
      resolveScope.dispose();
      saveScope.dispose();
    })
  );

  async function loadSshHosts(generation: number): Promise<void> {
    const signal = listScope.next();
    loadingHosts = true;
    try {
      const res = await fetchSshHosts({ signal, key: 'sshHosts:list' });
      if (signal.aborted || generation !== sessionGeneration) return;
      sshHosts = res.hosts ?? [];
    } catch (error) {
      if (!signal.aborted && generation === sessionGeneration && !isSocketAbort(error)) {
        sshHosts = [];
      }
    } finally {
      if (!signal.aborted && generation === sessionGeneration) loadingHosts = false;
    }
  }

  async function pickSshHost(entry: SshHostDto): Promise<void> {
    if (saving || !open) return;
    draft.ssh = entry.host;
    if (!editingName && !draft.name.trim()) {
      draft.name = entry.host;
    }
    dropdownOpen = false;
    errorMessage = '';

    const generation = sessionGeneration;
    const signal = resolveScope.next();
    resolvingHost = entry.host;
    try {
      const target = await resolveSshTarget(entry.host, {
        signal,
        key: `sshHosts:target:${entry.host}`
      });
      if (signal.aborted || generation !== sessionGeneration) return;
      resolvedTarget = target;
    } catch {
      if (!signal.aborted && generation === sessionGeneration) {
        resolvedTarget = null;
      }
    } finally {
      if (!signal.aborted && generation === sessionGeneration && resolvingHost === entry.host) {
        resolvingHost = null;
      }
    }
  }

  async function handleSave(connectAfter: boolean): Promise<void> {
    if (saving || !open) return;
    statusMessage = '';
    errorMessage = '';
    const effectiveDraft: RemoteMachineDraft = {
      ...draft,
      name: draft.name.trim() || draft.ssh.trim()
    };
    const validated = buildSaveMachineArgs(effectiveDraft, savedNames, editingName);
    if (!validated.ok) {
      errorMessage = validated.error;
      return;
    }

    const generation = sessionGeneration;
    const signal = saveScope.next();
    saving = true;
    const savedName = validated.args.name;
    try {
      await saveMachine(validated.args, { signal });
      if (signal.aborted || generation !== sessionGeneration) return;
      if (connectAfter) {
        statusMessage = `Connecting to ${savedName}…`;
        const res = await connectMachine(savedName, { signal });
        if (signal.aborted || generation !== sessionGeneration) return;
        if (!isMachineConnected(res) && res.reason) {
          errorMessage = `Saved ${savedName}, but couldn't connect yet: ${res.reason}`;
          statusMessage = '';
          return;
        }
      }
      closeModal();
    } catch (error) {
      if (!signal.aborted && generation === sessionGeneration && !isSocketAbort(error)) {
        errorMessage = presentError(error).summary;
      }
    } finally {
      if (!signal.aborted && generation === sessionGeneration) {
        saving = false;
      }
    }
  }

  function handleWindowKeyDown(event: KeyboardEvent): void {
    if (!open || !dropdownOpen || filteredHosts.length === 0) return;
    if ((event.metaKey || event.ctrlKey) && !event.shiftKey && !event.altKey) {
      const digit = Number.parseInt(event.key, 10);
      if (digit >= 1 && digit <= 9) {
        const picked = filteredHosts[digit - 1];
        if (picked) {
          event.preventDefault();
          void pickSshHost(picked);
        }
      }
    }
  }

  function handleOpenChange(next: boolean): void {
    if (!next) closeModal();
  }
</script>

<svelte:window onkeydown={handleWindowKeyDown} />

<Dialog.Root {open} onOpenChange={handleOpenChange}>
  <Dialog.Content
    class="border-border/80 bg-card sm:max-w-[500px]"
    data-occludes-chat=""
    data-testid="add-machine-modal"
  >
    <Dialog.Header>
      <div class="flex items-center gap-2.5">
        <span class="bg-secondary inline-flex size-8 items-center justify-center rounded-lg">
          <Terminal class="size-4 text-[var(--color-text-2)]" aria-hidden="true" />
        </span>
        <div class="flex flex-col">
          <Dialog.Title class="text-[15px] font-semibold">
            {editingName ? `Edit ${editingName}` : 'Add remote computer'}
          </Dialog.Title>
          <Dialog.Description class="text-[12px] text-[var(--color-text-3)]">
            Pick a host from your local SSH config or enter an SSH address.
          </Dialog.Description>
        </div>
      </div>
    </Dialog.Header>

    <form
      class="flex flex-col gap-3.5 pt-1"
      onsubmit={(event) => {
        event.preventDefault();
        void handleSave(true);
      }}
    >
      <!-- Searchable SSH host or alias with ⌘1..⌘9 quick-pick -->
      <div class="relative flex flex-col gap-1.5">
        <label for="add-machine-ssh" class="text-[12px] font-medium">SSH host or alias</label>
        <div class="relative">
          <Search
            class="pointer-events-none absolute top-1/2 left-2.5 size-3.5 -translate-y-1/2 text-[var(--color-text-3)]"
            aria-hidden="true"
          />
          <Input
            id="add-machine-ssh"
            bind:value={draft.ssh}
            placeholder="Search hosts or type user@host"
            autocomplete="off"
            disabled={saving}
            class="h-9 pl-8 font-mono text-[12.5px]"
            onfocus={() => {
              if (!editingName && sshHosts.length > 0) dropdownOpen = true;
            }}
            oninput={() => {
              resolveScope.next();
              resolvingHost = null;
              resolvedTarget = null;
              if (!editingName && sshHosts.length > 0) dropdownOpen = true;
            }}
          />
        </div>

        {#if !editingName && dropdownOpen && (loadingHosts || filteredHosts.length > 0)}
          <div
            class="border-border/80 bg-popover mt-0.5 flex max-h-[210px] flex-col overflow-y-auto rounded-lg border p-1 shadow-lg"
            role="listbox"
            aria-label="Known SSH hosts"
          >
            {#if loadingHosts}
              <span class="flex items-center gap-2 px-2.5 py-2 text-[12px] text-[var(--color-text-3)]">
                <WorkingSpinner size={12} />Reading ~/.ssh/config…
              </span>
            {:else}
              {#each filteredHosts as entry, idx (entry.host)}
                <button
                  type="button"
                  role="option"
                  aria-selected={draft.ssh === entry.host}
                  class="hover:bg-accent/70 flex items-center justify-between gap-2 rounded-md px-2.5 py-1.5 text-left transition-colors"
                  onclick={() => void pickSshHost(entry)}
                >
                  <div class="flex min-w-0 items-baseline gap-2">
                    <span class="truncate font-mono text-[12.5px] font-medium">{entry.host}</span>
                    {#if entry.hostName && entry.hostName !== entry.host}
                      <span class="truncate font-mono text-[11px] text-[var(--color-text-3)]">
                        {entry.hostName}
                      </span>
                    {/if}
                  </div>
                  <span class="shrink-0 font-mono text-[11px] text-[var(--color-text-3)]">
                    ⌘{idx + 1}
                  </span>
                </button>
              {/each}
            {/if}
          </div>
        {/if}

        {#if resolvingHost}
          <span class="flex items-center gap-1.5 text-[11.5px] text-[var(--color-text-3)]">
            <WorkingSpinner size={11} />Reading SSH settings for {resolvingHost}…
          </span>
        {:else if resolvedTarget}
          <div class="bg-secondary/45 flex flex-wrap items-center gap-x-4 gap-y-1 rounded-md px-2.5 py-1.5 font-mono text-[11.5px] text-[var(--color-text-2)]">
            <span>User: <strong>{resolvedTarget.user}</strong></span>
            <span>Host: <strong>{resolvedTarget.hostName}</strong></span>
            <span>SSH port: <strong>{resolvedTarget.port}</strong></span>
            <span>Assembly port: <strong>{draft.port.trim() || DEFAULT_REMOTE_PORT}</strong></span>
          </div>
        {/if}
      </div>

      {#if !editingName}
        <label class="flex flex-col gap-1.5">
          <span class="text-[12px] font-medium">Display name</span>
          <Input
            bind:value={draft.name}
            placeholder={draft.ssh.trim() || 'Workbox'}
            autocomplete="off"
            disabled={saving}
            class="h-9 text-[13px]"
          />
        </label>
      {/if}

      <!-- Collapsed Advanced (Assembly listener port & token file) -->
      <div class="flex flex-col gap-2">
        <button
          type="button"
          class="inline-flex w-fit items-center gap-1 text-[12px] text-[var(--color-text-3)] transition-colors hover:text-[var(--color-text)]"
          aria-expanded={showAdvanced}
          onclick={() => (showAdvanced = !showAdvanced)}
        >
          {#if showAdvanced}
            <ChevronDown class="size-3.5" aria-hidden="true" />
          {:else}
            <ChevronRight class="size-3.5" aria-hidden="true" />
          {/if}
          <span>Advanced connection settings</span>
        </button>

        {#if showAdvanced}
          <div class="border-border/60 bg-background/40 grid grid-cols-1 gap-3 rounded-lg border p-3 sm:grid-cols-2">
            <label class="flex flex-col gap-1 text-[12px]">
              <span class="text-muted-foreground">Assembly port</span>
              <Input
                bind:value={draft.port}
                placeholder={DEFAULT_REMOTE_PORT}
                autocomplete="off"
                disabled={saving}
                class="h-8 font-mono text-[12px]"
              />
            </label>
            <label class="flex flex-col gap-1 text-[12px]">
              <span class="text-muted-foreground">Token file</span>
              <Input
                bind:value={draft.tokenFile}
                placeholder={DEFAULT_REMOTE_TOKEN_FILE}
                autocomplete="off"
                disabled={saving}
                class="h-8 font-mono text-[12px]"
              />
            </label>
          </div>
        {/if}
      </div>

      {#if statusMessage}
        <p class="flex items-center gap-2 text-[12px] text-[var(--color-text-2)]">
          <WorkingSpinner size={12} />{statusMessage}
        </p>
      {/if}
      {#if errorMessage}
        <p class="text-destructive text-[12px]" role="alert">{errorMessage}</p>
      {/if}

      <div class="flex items-center justify-end gap-2 pt-1">
        <Button
          type="button"
          variant="ghost"
          size="sm"
          onclick={closeModal}
        >
          Cancel
        </Button>
        <Button
          type="button"
          variant="secondary"
          size="sm"
          disabled={saving || !draft.ssh.trim()}
          onclick={() => void handleSave(false)}
        >
          {editingName ? 'Save' : 'Save only'}
        </Button>
        <Button type="submit" variant="default" size="sm" disabled={saving || !draft.ssh.trim()}>
          {#if saving}
            <WorkingSpinner size={12} />Connecting…
          {:else}
            {editingName ? 'Save & connect' : 'Add & connect'}
          {/if}
        </Button>
      </div>
    </form>
  </Dialog.Content>
</Dialog.Root>
