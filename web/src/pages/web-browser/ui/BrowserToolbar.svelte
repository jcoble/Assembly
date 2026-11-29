<script lang="ts">
  /**
   * BrowserToolbar.svelte — the browser tab's single toolbar row.
   *
   * Replaces the Tauri native popup menu with a glass `PopoverMenu` carrying
   * `data-occludes-chat`, `.dismiss-backdrop`, and `Escape` dismissal.
   */
  import ArrowLeft from '@lucide/svelte/icons/arrow-left';
  import ArrowRight from '@lucide/svelte/icons/arrow-right';
  import Check from '@lucide/svelte/icons/check';
  import Ellipsis from '@lucide/svelte/icons/ellipsis';
  import Eraser from '@lucide/svelte/icons/eraser';
  import ExternalLink from '@lucide/svelte/icons/external-link';
  import MessageSquare from '@lucide/svelte/icons/message-square';
  import Pencil from '@lucide/svelte/icons/pencil';
  import RotateCw from '@lucide/svelte/icons/rotate-cw';
  import SquareDashedMousePointer from '@lucide/svelte/icons/square-dashed-mouse-pointer';
  import SquareDashed from '@lucide/svelte/icons/square-dashed';
  import Wrench from '@lucide/svelte/icons/wrench';

  import { cn } from '@/shared/lib';
  import { Button } from '@/shared/ui/button';
  import { Input } from '@/shared/ui/input';
  import { PopoverMenu } from '@/shared/ui/popover-menu';

  import type { BrowserPanelTool } from '../model/webBrowserTypes.ts';

  interface Props {
    address: string;
    tool: BrowserPanelTool;
    canGoBack: boolean;
    canGoForward: boolean;
    annotationCount: number;
    listOpen: boolean;
    onAddressInput(value: string): void;
    onNavigate(): void;
    onBack(): void;
    onForward(): void;
    onReload(): void;
    onToolChange(tool: BrowserPanelTool): void;
    onToggleList(): void;
    onOpenDevtools?: () => void;
    onOpenExternal?: () => void;
  }

  let {
    address,
    tool,
    canGoBack,
    canGoForward,
    annotationCount,
    listOpen,
    onAddressInput,
    onNavigate,
    onBack,
    onForward,
    onReload,
    onToolChange,
    onToggleList,
    onOpenDevtools,
    onOpenExternal
  }: Props = $props();

  const ROUND = 'size-[28px] rounded-full p-0 [&_svg]:size-[16px]';

  let moreOpen = $state(false);

  function choose(next: BrowserPanelTool): void {
    moreOpen = false;
    onToolChange(next === tool ? 'browse' : next);
  }
</script>

<div class="@container flex h-[44px] items-center gap-2 px-2" data-testid="browser-toolbar">
  <div class="flex flex-none items-center rounded-full bg-muted p-[2px]">
    <Button
      variant="ghost"
      class={ROUND}
      aria-label="Go back"
      disabled={!canGoBack}
      data-testid="browser-back"
      onclick={onBack}
    >
      <ArrowLeft aria-hidden="true" />
    </Button>
    <Button
      variant="ghost"
      class={ROUND}
      aria-label="Go forward"
      disabled={!canGoForward}
      data-testid="browser-forward"
      onclick={onForward}
    >
      <ArrowRight aria-hidden="true" />
    </Button>
    <span class="mx-[2px] h-[16px] w-px bg-border" aria-hidden="true"></span>
    <Button
      variant="ghost"
      class={ROUND}
      aria-label="Reload the page"
      data-testid="browser-reload"
      onclick={onReload}
    >
      <RotateCw aria-hidden="true" />
    </Button>
  </div>

  <Button
    variant="ghost"
    class={cn(
      'h-[32px] flex-none gap-1.5 rounded-full bg-muted px-3 text-[13px] @max-[640px]:px-2 [&_svg]:size-[16px]',
      tool === 'element' && 'bg-foreground/16 text-foreground'
    )}
    aria-label={tool === 'element'
      ? 'Stop marking elements'
      : 'Annotate: mark an element on the page'}
    aria-pressed={tool === 'element'}
    data-testid="browser-tool-element"
    onclick={() => choose('element')}
  >
    <SquareDashedMousePointer aria-hidden="true" />
    <span class="@max-[640px]:hidden">Annotate</span>
  </Button>

  <form
    class="min-w-0 flex-1"
    onsubmit={(event) => {
      event.preventDefault();
      onNavigate();
    }}
  >
    <Input
      aria-label="Address"
      placeholder="Enter an http, https, or file address"
      value={address}
      class="h-[32px] rounded-full border-0 bg-muted px-3 text-center text-[13px] focus:text-left focus-visible:ring-2 focus-visible:ring-ring/50 dark:bg-muted"
      data-testid="browser-address"
      oninput={(event) => onAddressInput(event.currentTarget.value)}
    />
  </form>

  <div class="relative flex flex-none items-center rounded-full bg-muted p-[2px]">
    <Button
      variant="ghost"
      class={ROUND}
      aria-label={listOpen ? 'Hide the list of marks' : 'Show the list of marks'}
      aria-pressed={listOpen}
      disabled={annotationCount === 0}
      data-testid="browser-annotation-list-toggle"
      onclick={onToggleList}
    >
      <MessageSquare aria-hidden="true" />
    </Button>
    <Button
      variant="ghost"
      class={ROUND}
      aria-label="More marking tools"
      aria-expanded={moreOpen}
      data-testid="browser-more"
      onclick={() => (moreOpen = !moreOpen)}
    >
      <Ellipsis aria-hidden="true" />
    </Button>

    <PopoverMenu open={moreOpen} align="right" minWidth={230} onClose={() => (moreOpen = false)}>
      <button
        type="button"
        class="more-item"
        role="menuitemcheckbox"
        aria-checked={tool === 'region'}
        data-testid="browser-tool-region"
        onclick={() => choose('region')}
      >
        <SquareDashed size={14} aria-hidden="true" />
        <span>Draw a region</span>
        {#if tool === 'region'}<Check size={13} class="ml-auto" aria-hidden="true" />{/if}
      </button>
      <button
        type="button"
        class="more-item"
        role="menuitemcheckbox"
        aria-checked={tool === 'drawing'}
        data-testid="browser-tool-drawing"
        onclick={() => choose('drawing')}
      >
        <Pencil size={14} aria-hidden="true" />
        <span>Draw with a marker</span>
        {#if tool === 'drawing'}<Check size={13} class="ml-auto" aria-hidden="true" />{/if}
      </button>
      <button
        type="button"
        class="more-item"
        role="menuitemcheckbox"
        aria-checked={tool === 'erasing'}
        data-testid="browser-tool-erasing"
        onclick={() => choose('erasing')}
      >
        <Eraser size={14} aria-hidden="true" />
        <span>Erase marks</span>
        {#if tool === 'erasing'}<Check size={13} class="ml-auto" aria-hidden="true" />{/if}
      </button>
      {#if onOpenDevtools || onOpenExternal}
        <div class="more-sep" role="separator"></div>
        {#if onOpenDevtools}
          <button
            type="button"
            class="more-item"
            role="menuitem"
            onclick={() => {
              moreOpen = false;
              onOpenDevtools();
            }}
          >
            <Wrench size={14} aria-hidden="true" />
            <span>Open developer tools</span>
          </button>
        {/if}
        {#if onOpenExternal}
          <button
            type="button"
            class="more-item"
            role="menuitem"
            onclick={() => {
              moreOpen = false;
              onOpenExternal();
            }}
          >
            <ExternalLink size={14} aria-hidden="true" />
            <span>Open in external browser</span>
          </button>
        {/if}
      {/if}
    </PopoverMenu>
  </div>
</div>

<style>
  .more-item {
    display: flex;
    align-items: center;
    gap: 8px;
    width: 100%;
    padding: 6px 10px;
    border: 0;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-text);
    font: inherit;
    font-size: 12.5px;
    text-align: left;
    white-space: nowrap;
    cursor: pointer;
  }

  .more-item:hover {
    background: var(--color-selected);
  }

  .more-sep {
    height: 1px;
    margin: 4px 6px;
    background: var(--color-border);
  }
</style>
