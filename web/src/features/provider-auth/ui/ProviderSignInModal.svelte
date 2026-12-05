<!--
  ProviderSignInModal.svelte — Centered top-layer modal for provider sign-in triggered
  from GPUI's New Conversation composer or a blocked session. Renders above Chat and the
  right workbench drawer (`data-occludes-chat`).
-->
<script lang="ts">
  import { notifyProviderSignedIn } from '@/shared/native-host';
  import * as Dialog from '@/shared/ui/dialog';
  import { ProviderIcon } from '@/shared/ui/provider-icon';
  import { providerSignInModalStore } from '../model/providerSignInModalStore.svelte';
  import ProviderSignInPanel from './ProviderSignInPanel.svelte';

  const target = $derived(providerSignInModalStore.target);
</script>

<Dialog.Root
  open={target !== null}
  onOpenChange={(next) => {
    if (!next) providerSignInModalStore.close();
  }}
>
  {#if target}
    <Dialog.Content class="max-w-[460px]" data-occludes-chat="">
      <Dialog.Header>
        <div class="flex items-center gap-2.5">
          <ProviderIcon icon={target.icon ?? null} size={16} />
          <div class="flex flex-col">
            <Dialog.Title>Sign in to {target.providerName}</Dialog.Title>
            <Dialog.Description>{target.machineLabel}</Dialog.Description>
          </div>
        </div>
      </Dialog.Header>

      <ProviderSignInPanel
        {target}
        autoCheck={true}
        autoStart={true}
        onSignedIn={() => {
          notifyProviderSignedIn();
        }}
      />
    </Dialog.Content>
  {/if}
</Dialog.Root>
