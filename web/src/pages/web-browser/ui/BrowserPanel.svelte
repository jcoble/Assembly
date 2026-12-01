<script lang="ts">
  /**
   * BrowserPanel.svelte — embedded browser tab pane with toolbar, URL bar,
   * native bounds coordination, and interactive annotation & mini-composer layer.
   */
  import { tick, untrack } from 'svelte';
  import ArrowUp from '@lucide/svelte/icons/arrow-up';
  import Globe from '@lucide/svelte/icons/globe';
  import X from '@lucide/svelte/icons/x';

  import { hasNativeHostIpc } from '@/shared/native-host';
  import { workbenchNavigationStore } from '@/shared/routing';
  import { Button } from '@/shared/ui/button';
  import { EmptyState } from '@/shared/ui/empty-state';
  import { IconButton } from '@/shared/ui/icon-button';

  import { subscribeToBrowserNavigation } from '../api/webBrowserSocket.ts';
  import {
    boundsForHost,
    HIDDEN_PLACEMENT,
    HOST_MIN_SIZE,
    samePlacement,
    usableHostRect,
    type HostPlacement
  } from '../lib/browserPanelBounds.ts';
  import { normalizeBrowserUrl } from '../lib/normalizeBrowserUrl.ts';
  import { createWebBrowserMarkupState } from '../model/webBrowserMarkupController.svelte.ts';
  import {
    collapseBrowserToControl,
    setBrowserPresentationMode
  } from '../model/webBrowserModel.ts';
  import {
    activateBrowser,
    browser,
    browserModelContext,
    captureBrowserState,
    hasRestoredBrowserTabs,
    releaseBrowserWorkspace,
    reloadBrowserFrame,
    selectBrowserPageTab,
    setBrowserUrl,
    syncBrowserNavigation
  } from '../model/webBrowserStore.svelte.ts';
  import type {
    BrowserTabState,
    SessionBrowserWorkspace
  } from '../model/webBrowserTypes.ts';
  import BrowserMarkupOverlay from './BrowserMarkupOverlay.svelte';
  import BrowserToolbar from './BrowserToolbar.svelte';

  interface Props {
    visible: boolean;
    panelOpen: boolean;
    root: string;
    ownedId: string | null;
    tabId?: string;
    initialUrl?: string;
    onWorkspaceChange?(ownedId: string, state: SessionBrowserWorkspace): void;
  }

  let {
    visible,
    panelOpen,
    root,
    ownedId,
    tabId = '',
    initialUrl = '',
    onWorkspaceChange
  }: Props = $props();

  let pageHost = $state<HTMLDivElement | null>(null);
  let chromeHost = $state<HTMLDivElement | null>(null);
  let address = $state('');
  let addressEdited = $state(false);
  let layoutTick = $state(0);

  const nativeHost = hasNativeHostIpc();

  const activeTab = $derived<BrowserTabState | null>(
    browser.workspace.activeTabId
      ? browser.workspace.tabs[browser.workspace.activeTabId] ?? null
      : null
  );

  const markup = createWebBrowserMarkupState({
    getActiveTab: () => activeTab,
    getOwnedId: () => ownedId,
    getRoot: () => root,
    getViewportSize: () => {
      const placement = wantedPlacement(true);
      const base = placement.kind === 'bounds' ? placement.bounds : hostRect();
      if (!base) return null;
      const preset = activeTab?.viewport;
      const width =
        preset && typeof preset.width === 'number' && preset.width > 0
          ? Math.min(base.width, preset.width)
          : base.width;
      const height =
        preset && typeof preset.height === 'number' && preset.height > 0
          ? Math.min(base.height, preset.height)
          : base.height;
      return { width, height };
    }
  });

  const addressValue = $derived(addressEdited ? address : browser.inputUrl || browser.url);
  const errorText = $derived(markup.failure || activeTab?.error || browser.error);
  const chosenTabId = $derived(captureBrowserState().activeTabId);
  const isLiveNative = $derived(
    visible && !markup.showsStill && Boolean(browser.url) && nativeHost
  );

  function hostRect(): { x: number; y: number; width: number; height: number } | null {
    if (!pageHost || typeof window === 'undefined') return null;
    const rect = pageHost.getBoundingClientRect();
    const frame = pageHost.closest<HTMLElement>('.secondary-card')?.getBoundingClientRect();
    const width = (frame ? Math.min(rect.right, frame.right) : rect.right) - rect.left;
    if (width < 1 || rect.height < 1) return null;
    return { x: rect.left, y: rect.top, width, height: rect.height };
  }

  function windowSize(): { width: number; height: number } {
    return { width: window.innerWidth, height: window.innerHeight };
  }

  function wantedPlacement(onScreen: boolean): HostPlacement {
    if (!onScreen || typeof window === 'undefined') return HIDDEN_PLACEMENT;
    const rect = hostRect();
    if (!usableHostRect(rect)) return HIDDEN_PLACEMENT;
    return { kind: 'bounds', bounds: boundsForHost(rect, windowSize()) };
  }

  let placed: HostPlacement | null = null;
  let placedTabId: string | null = null;

  function sendPlacement(next: HostPlacement): void {
    const activeId = browser.workspace.activeTabId;
    if (placed && placedTabId === activeId && samePlacement(next, placed)) return;
    try {
      if (next.kind === 'hidden') {
        if (!browser.workspace.activeTabId || !browser.workspace.activated) {
          placed = next;
          return;
        }
        collapseBrowserToControl(browserModelContext());
      } else {
        setBrowserPresentationMode(browserModelContext(), 'floating', {
          window: windowSize(),
          bounds: next.bounds,
          minSize: HOST_MIN_SIZE
        });
        if (!browser.workspace.activeTabId) {
          placed = null;
          return;
        }
      }
      placed = next;
      placedTabId = activeId;
    } catch (error) {
      markup.say(error);
    }
  }

  function placeBeforeOpening(): void {
    const wanted = wantedPlacement(true);
    if (wanted.kind !== 'bounds') return;
    try {
      setBrowserPresentationMode(browserModelContext(), 'floating', {
        window: windowSize(),
        bounds: wanted.bounds,
        minSize: HOST_MIN_SIZE
      });
    } catch (error) {
      markup.say(error);
    }
    placed = null;
  }

  function persistWorkspace(): void {
    if (ownedId) onWorkspaceChange?.(ownedId, captureBrowserState());
  }

  function navigate(): void {
    const next = normalizeBrowserUrl(addressValue);
    if (!next) {
      markup.setFailure('Enter an http, https, or file address');
      return;
    }
    markup.setFailure('');
    if (ownedId) browser.workspace.ownedId = ownedId;
    placeBeforeOpening();
    activateBrowser();
    setBrowserUrl(next, tabId || undefined);
    persistWorkspace();
    addressEdited = false;
    markup.dropStill();
    layoutTick += 1;
  }

  async function step(direction: 'back' | 'forward'): Promise<void> {
    if (!activeTab) return;
    const target = {
      workspaceId: activeTab.workspaceId,
      tabId: activeTab.id,
      generation: activeTab.generation
    };
    try {
      if (direction === 'back') await browser.backend.go_back_browser_tab(target);
      else await browser.backend.go_forward_browser_tab(target);
    } catch (error) {
      markup.say(error);
    }
  }

  async function openDevtools(): Promise<void> {
    if (!activeTab || !browser.backend.open_browser_tab_devtools) return;
    try {
      await browser.backend.open_browser_tab_devtools({
        workspaceId: activeTab.workspaceId,
        tabId: activeTab.id,
        generation: activeTab.generation
      });
    } catch (error) {
      markup.say(error);
    }
  }

  async function openExternal(): Promise<void> {
    if (!activeTab || !browser.backend.open_browser_tab_external) return;
    try {
      await browser.backend.open_browser_tab_external({
        workspaceId: activeTab.workspaceId,
        tabId: activeTab.id,
        generation: activeTab.generation
      });
    } catch (error) {
      markup.say(error);
    }
  }

  $effect(() => {
    const nextTabId = tabId.trim();
    if (!nextTabId) return;
    untrack(() => {
      selectBrowserPageTab(nextTabId);
      placed = null;
      layoutTick += 1;
    });
  });

  $effect(() => {
    if (!initialUrl.trim()) return;
    const requested = initialUrl;
    untrack(() => {
      address = requested;
      addressEdited = true;
      navigate();
    });
  });

  $effect(() => {
    void chosenTabId;
    untrack(() => {
      markup.setFailure('');
      address = '';
      addressEdited = false;
      markup.dropStill();
      layoutTick += 1;
    });
  });

  async function bumpLayoutAfterTick(isCancelled: () => boolean): Promise<void> {
    await tick();
    if (!isCancelled()) layoutTick += 1;
  }

  $effect(() => {
    void workbenchNavigationStore.secondaryExpanded;
    void workbenchNavigationStore.rightPanelOpen;
    if (!pageHost) return;
    let cancelled = false;
    const observer = new ResizeObserver(() => {
      if (!cancelled) layoutTick += 1;
    });
    observer.observe(pageHost);
    if (chromeHost) observer.observe(chromeHost);
    if (typeof document !== 'undefined') {
      for (const el of document.querySelectorAll(
        '.rail-card, #native-chat-slot, .center-area, .secondary-card, .right-column'
      )) {
        observer.observe(el);
      }
    }
    void bumpLayoutAfterTick(() => cancelled);
    return () => {
      cancelled = true;
      observer.disconnect();
    };
  });

  $effect(() => {
    if (typeof window === 'undefined') return;
    const onResize = (): void => {
      layoutTick += 1;
    };
    window.addEventListener('resize', onResize);
    return () => window.removeEventListener('resize', onResize);
  });

  $effect(() => {
    const onScreen = visible && !markup.showsStill && Boolean(browser.url);
    void layoutTick;
    void browser.workspace.activeTabId;
    untrack(() => sendPlacement(wantedPlacement(onScreen)));
  });

  $effect(() => {
    const requestedId = tabId.trim() || undefined;
    const wanted =
      visible &&
      (Boolean(browser.url) || hasRestoredBrowserTabs(requestedId)) &&
      !browser.workspace.activeTabId;
    if (!wanted) return;
    untrack(() => {
      placeBeforeOpening();
      activateBrowser();
      layoutTick += 1;
    });
  });

  let owningResources = false;
  $effect(() => {
    const ownsResources = panelOpen;
    void ownedId;
    void root;
    untrack(() => {
      if (owningResources) {
        releaseBrowserWorkspace();
        markup.discard();
      }
      owningResources = ownsResources;
    });
  });

  $effect(() => () => {
    if (owningResources) untrack(releaseBrowserWorkspace);
    markup.dispose();
  });

  $effect(() => {
    if (!panelOpen) return;
    return untrack(() =>
      subscribeToBrowserNavigation((event) => {
        syncBrowserNavigation(event);
        persistWorkspace();
      })
    );
  });
</script>

<div class="browser-panel" class:live-native={isLiveNative} data-testid="browser-panel">
  <div class="chrome" bind:this={chromeHost} data-testid="browser-panel-chrome">
    <BrowserToolbar
      address={addressValue}
      tool={markup.tool}
      canGoBack={activeTab?.canGoBack ?? false}
      canGoForward={activeTab?.canGoForward ?? false}
      onAddressInput={(value) => {
        addressEdited = true;
        address = value;
      }}
      onNavigate={navigate}
      onBack={() => void step('back')}
      onForward={() => void step('forward')}
      onReload={() => void reloadBrowserFrame()}
      onToolChange={(next) => void markup.chooseTool(next)}
      annotationCount={markup.annotations.length}
      listOpen={markup.listOpen}
      onToggleList={() => markup.toggleList()}
      onOpenDevtools={() => void openDevtools()}
      onOpenExternal={() => void openExternal()}
    />
    {#if markup.showsStill}
      <div class="annotation-header" data-testid="browser-annotation-header">
        <span>Annotating <span aria-hidden="true">·</span> {markup.annotatingHost}</span>
        <div class="annotation-header-actions">
          <IconButton
            label="Discard annotations"
            size="xs"
            variant="ghost"
            onclick={() => markup.discard()}
          >
            <X aria-hidden="true" />
          </IconButton>
          <Button
            size="sm"
            disabled={!markup.readyToSend || markup.busy}
            onclick={() => void markup.send()}
          >
            <ArrowUp aria-hidden="true" />
            Send
          </Button>
        </div>
      </div>
    {/if}
  </div>

  <div class="page" bind:this={pageHost} data-testid="browser-page-host">
    {#if !browser.url}
      <EmptyState
        title="No page open"
        body="Enter an http, https, or local file address above to open one here."
      >
        {#snippet icon()}<Globe strokeWidth={1.5} aria-hidden="true" />{/snippet}
      </EmptyState>
    {:else if !markup.showsStill && !nativeHost}
      <EmptyState
        title={activeTab?.title || browser.url}
        body="Live embedded browser pages render inside the Assembly desktop window."
      >
        {#snippet icon()}<Globe strokeWidth={1.5} aria-hidden="true" />{/snippet}
      </EmptyState>
    {/if}

    {#if markup.showsStill && visible}
      <BrowserMarkupOverlay
        tool={markup.tool}
        marks={markup.marks}
        annotations={markup.numbered}
        inkCount={markup.strokes.length}
        backdrop={markup.backdrop}
        highlight={markup.hovered}
        editingId={markup.editingId}
        layerSize={markup.layerSize}
        renderedBox={markup.renderedBox}
        description={markup.description}
        busy={markup.busy}
        listOpen={markup.listOpen}
        canSend={markup.canSend}
        onAddShape={(shape) => void markup.addShape(shape)}
        onEraseShape={(id) => markup.eraseShape(id)}
        onHover={(point) => markup.hoverAt(point)}
        onPick={(point) => void markup.pickAt(point)}
        onResize={(size) => markup.setLayerSize(size)}
        onLabel={(id, label) => markup.label(id, label)}
        onEdit={(id) => markup.setEditingId(id)}
        onDoneEditing={() => markup.setEditingId(null)}
        onDescriptionChange={(value) => markup.setDescription(value)}
        onToggleList={() => markup.toggleList()}
        onRemoveAnnotation={(id) => markup.forgetAnnotation(id)}
        onDiscard={() => markup.discard()}
        onSend={() => void markup.send()}
      />
    {/if}
  </div>

  {#if errorText}
    <p class="failure" role="alert" data-testid="browser-panel-error">{errorText}</p>
  {/if}
</div>

<style>
  .browser-panel {
    display: grid;
    height: 100%;
    width: 100%;
    grid-template-columns: minmax(0, 1fr);
    grid-template-rows: auto minmax(0, 1fr) auto;
    background: var(--color-surface);
  }

  .browser-panel.live-native {
    background: transparent;
  }

  .chrome {
    background: var(--color-surface-solid);
  }

  .annotation-header {
    display: flex;
    min-width: 0;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    border-bottom: 1px solid var(--color-border);
    padding: 6px 12px;
    font-size: 12px;
    font-weight: 600;
    color: var(--color-text);
  }

  .annotation-header > span {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .annotation-header-actions {
    display: flex;
    flex: none;
    align-items: center;
    gap: 4px;
  }

  .page {
    position: relative;
    display: grid;
    min-height: 0;
    align-content: center;
    overflow: hidden;
  }

  .failure {
    margin: 0;
    border-top: 1px solid var(--color-border);
    padding: 8px 12px;
    font-size: 12px;
    color: var(--color-bad);
    background: var(--color-surface-solid);
  }
</style>
