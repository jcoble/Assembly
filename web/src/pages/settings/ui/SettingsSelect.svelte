<script lang="ts">
  /**
   * SettingsSelect.svelte — click-to-open select used across Settings.
   *
   * Opens on click (never pointerdown, avoiding native WebView immediate-dismiss),
   * renders a full-viewport `.dismiss-backdrop` + floating listbox both tagged
   * `data-occludes-chat`, and consumes Escape before window-level Settings Escape.
   */
  import { untrack } from 'svelte';
  import Check from '@lucide/svelte/icons/check';
  import ChevronDown from '@lucide/svelte/icons/chevron-down';
  import Search from '@lucide/svelte/icons/search';

  export type SettingsSelectItem = { value: string; label: string };

  interface Props {
    items: SettingsSelectItem[];
    value: string;
    ariaLabel: string;
    onChange: (value: string) => void;
    searchable?: boolean;
    disabled?: boolean;
    placeholder?: string;
  }

  let {
    items,
    value,
    ariaLabel,
    onChange,
    searchable = false,
    disabled = false,
    placeholder = 'Select…'
  }: Props = $props();

  let open = $state(false);
  let filter = $state('');
  let activeIndex = $state(0);
  let openUpward = $state(false);
  let triggerEl = $state<HTMLButtonElement | null>(null);
  let searchEl = $state<HTMLInputElement | null>(null);

  const selectedLabel = $derived(
    items.find((item) => item.value === value)?.label ?? (value || placeholder)
  );

  const filteredItems = $derived.by(() => {
    const needle = searchable ? filter.trim().toLowerCase() : '';
    if (!needle) return items;
    return items.filter(
      (item) =>
        item.label.toLowerCase().includes(needle) || item.value.toLowerCase().includes(needle)
    );
  });

  function close(): void {
    open = false;
    filter = '';
  }

  function openMenu(): void {
    if (disabled) return;
    filter = '';
    const idx = items.findIndex((item) => item.value === value);
    activeIndex = idx >= 0 ? idx : 0;
    if (triggerEl && typeof window !== 'undefined') {
      const rect = triggerEl.getBoundingClientRect();
      openUpward = window.innerHeight - rect.bottom < 250 && rect.top > 250;
    } else {
      openUpward = false;
    }
    open = true;
  }

  function toggleMenu(): void {
    if (open) close();
    else openMenu();
  }

  function pick(nextValue: string): void {
    close();
    if (nextValue !== value) {
      onChange(nextValue);
    }
    triggerEl?.focus();
  }

  function handleWindowKeyDown(event: KeyboardEvent): void {
    if (!open) return;
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      close();
      triggerEl?.focus();
      return;
    }
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      if (filteredItems.length > 0) {
        activeIndex = (activeIndex + 1) % filteredItems.length;
      }
      return;
    }
    if (event.key === 'ArrowUp') {
      event.preventDefault();
      if (filteredItems.length > 0) {
        activeIndex = (activeIndex - 1 + filteredItems.length) % filteredItems.length;
      }
      return;
    }
    if (event.key === 'Enter') {
      const target = filteredItems[activeIndex];
      if (target) {
        event.preventDefault();
        pick(target.value);
      }
    }
  }

  $effect(() => {
    if (open && searchable) {
      untrack(() => searchEl?.focus());
    }
  });

  $effect(() => {
    if (activeIndex >= filteredItems.length) {
      activeIndex = Math.max(0, filteredItems.length - 1);
    }
  });
</script>

<svelte:window onkeydowncapture={handleWindowKeyDown} />

<div class="settings-select" data-open={open ? '' : undefined}>
  <button
    bind:this={triggerEl}
    type="button"
    class="select-trigger"
    class:focused={open}
    aria-label={ariaLabel}
    aria-haspopup="listbox"
    aria-expanded={open}
    {disabled}
    onclick={toggleMenu}
  >
    <span class="select-value" class:placeholder={!value}>{selectedLabel}</span>
    <ChevronDown size={15} class="select-chevron" aria-hidden="true" />
  </button>

  {#if open}
    <div
      class="dismiss-backdrop select-backdrop"
      data-occludes-chat=""
      aria-hidden="true"
      onpointerdown={(event) => {
        event.stopPropagation();
        close();
      }}
    ></div>

    <div
      class="select-dropdown"
      class:upward={openUpward}
      role="listbox"
      tabindex="-1"
      aria-label={ariaLabel}
      data-occludes-chat=""
      onpointerdown={(event) => event.stopPropagation()}
    >
      {#if searchable}
        <div class="select-search-row">
          <Search size={13} class="select-search-icon" aria-hidden="true" />
          <input
            bind:this={searchEl}
            bind:value={filter}
            type="text"
            class="select-search-input"
            placeholder="Filter…"
            aria-label={`Filter ${ariaLabel}`}
          />
        </div>
      {/if}

      <div class="select-options">
        {#if filteredItems.length === 0}
          <div class="select-empty">No matching options</div>
        {:else}
          {#each filteredItems as item, index (item.value)}
            {@const selected = item.value === value}
            <button
              type="button"
              role="option"
              aria-selected={selected}
              class="select-option"
              class:selected
              class:highlighted={index === activeIndex}
              onmouseenter={() => (activeIndex = index)}
              onclick={() => pick(item.value)}
            >
              <span class="option-label">{item.label}</span>
              {#if selected}
                <Check size={14} class="option-check" aria-hidden="true" />
              {/if}
            </button>
          {/each}
        {/if}
      </div>
    </div>
  {/if}
</div>

<style>
  .settings-select {
    position: relative;
    width: 100%;
  }

  .select-trigger {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    width: 100%;
    height: 32px;
    padding: 0 10px;
    border-radius: 8px;
    border: 1px solid var(--color-border);
    background: transparent;
    color: var(--color-text);
    font-size: 13px;
    text-align: left;
    cursor: pointer;
    transition: background 120ms ease, border-color 120ms ease, box-shadow 120ms ease;
  }

  .select-trigger:hover:not(:disabled) {
    background: var(--color-hover);
  }

  .select-trigger:focus-visible,
  .select-trigger.focused {
    outline: none;
    border-color: var(--color-focus-solid, var(--color-accent));
    box-shadow: 0 0 0 3px var(--color-focus);
  }

  .select-trigger:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .select-value {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .select-value.placeholder {
    color: var(--color-text-3);
  }

  .select-trigger :global(.select-chevron) {
    flex-shrink: 0;
    color: var(--color-text-3);
  }

  .select-backdrop {
    z-index: 299;
  }

  .select-dropdown {
    position: absolute;
    left: 0;
    right: 0;
    top: calc(100% + 4px);
    z-index: 300;
    display: flex;
    flex-direction: column;
    max-height: 260px;
    overflow: hidden;
    border-radius: 8px;
    border: 1px solid var(--color-border);
    background: var(--color-overlay, var(--color-elevated));
    box-shadow: 0 12px 32px rgba(0, 0, 0, 0.45);
  }

  .select-dropdown.upward {
    top: auto;
    bottom: calc(100% + 4px);
  }

  .select-search-row {
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 6px 8px;
    border-bottom: 1px solid var(--color-border);
    color: var(--color-text-3);
  }

  .select-search-input {
    flex: 1;
    min-width: 0;
    border: 0;
    background: transparent;
    color: var(--color-text);
    font-size: 12.5px;
    outline: none;
  }

  .select-search-input::placeholder {
    color: var(--color-text-3);
  }

  .select-options {
    overflow-y: auto;
    padding: 4px;
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .select-option {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    width: 100%;
    min-height: 30px;
    padding: 0 10px;
    border: 0;
    border-radius: 6px;
    background: transparent;
    color: var(--color-text);
    font-size: 13px;
    text-align: left;
    cursor: pointer;
  }

  .select-option.highlighted,
  .select-option:hover {
    background: var(--color-hover);
  }

  .select-option.selected {
    background: var(--color-selected);
  }

  .select-option :global(.option-check) {
    flex-shrink: 0;
    color: var(--color-accent);
  }

  .option-label {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .select-empty {
    padding: 8px 10px;
    font-size: 12px;
    color: var(--color-text-3);
  }
</style>
