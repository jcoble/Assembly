<script lang="ts">
  /** A single, lazy PTY for the workspace shown in the right panel. */
  import { onDestroy, onMount } from 'svelte';
  import { socketConnectionStore } from '@/shared/api';
  import { preferencesStore } from '@/shared/config';
  import { createAbortScope } from '@/shared/lib';
  import { WorkingSpinner } from '@/shared/ui/working-spinner';
  import { createSocketTerminalTransport } from '../api/terminalSessionAdapter';
  import {
    loadGhosttyModules,
    makeTerminalView,
    type TerminalView
  } from '../lib/ghosttyFactory';
  import {
    createTerminalSessionClient,
    type TerminalSessionClient,
    type TerminalSessionSnapshot,
    type TerminalStartRequest
  } from '../model/terminalSessionClient';

  interface Props {
    root: string;
    ownedId: string | null;
  }
  let { root, ownedId }: Props = $props();

  let host: HTMLElement;
  let snapshot = $state<TerminalSessionSnapshot>({
    state: 'starting',
    terminalId: null,
    exitCode: null,
    unavailableReason: null,
    error: null
  });

  let view: TerminalView | null = null;
  let session: TerminalSessionClient | null = null;
  let sizes: ResizeObserver | null = null;
  let stopReconnect: (() => void) | null = null;
  const scope = createAbortScope();
  let measured = { cols: 80, rows: 24 };
  let resizeReady = false;
  let closedUnownedId: string | null = null;

  async function closeUnownedTerminalBestEffort(terminalId: string): Promise<void> {
    if (closedUnownedId === terminalId) return;
    closedUnownedId = terminalId;
    const transport = createSocketTerminalTransport();
    try {
      await transport.close(terminalId);
    } catch {
      // Best-effort cleanup of an unowned folder-view terminal on unmount.
    }
  }

  const canRetry = $derived(
    Boolean(ownedId || root.trim()) &&
      (snapshot.state === 'ended' ||
        snapshot.state === 'unavailable' ||
        snapshot.state === 'uncertain' ||
        snapshot.state === 'error')
  );

  const statusLabel = $derived.by(() => {
    if (snapshot.state === 'starting') return 'Opening terminal…';
    if (snapshot.state === 'ended') {
      return snapshot.exitCode !== null
        ? `Terminal exited (code ${snapshot.exitCode})`
        : 'Terminal exited';
    }
    if (snapshot.state === 'unavailable') {
      if (snapshot.unavailableReason === 'connection_lost') {
        return 'Connection to terminal lost — waiting to reconnect…';
      }
      if (snapshot.unavailableReason === 'terminal_missing') {
        return 'Terminal is no longer running on its host.';
      }
      if (snapshot.unavailableReason === 'source_changed') {
        return 'Terminal host changed. Restart to open a new shell.';
      }
      return snapshot.error || 'Terminal is unavailable.';
    }
    if (snapshot.state === 'uncertain') {
      return snapshot.error || 'Terminal state is uncertain after connection loss.';
    }
    return snapshot.error || 'Terminal could not be started.';
  });

  function buildStartRequest(): TerminalStartRequest {
    if (ownedId) {
      return {
        owner: ownedId,
        cols: measured.cols,
        rows: measured.rows
      };
    }
    return {
      cwd: root.trim(),
      cols: measured.cols,
      rows: measured.rows
    };
  }

  async function start(signal: AbortSignal): Promise<void> {
    cleanupRuntime();

    if (!ownedId && !root.trim()) {
      snapshot = {
        state: 'error',
        terminalId: null,
        exitCode: null,
        unavailableReason: null,
        error: 'Pick an Assembly session or local workspace to open its terminal.'
      };
      return;
    }

    snapshot = {
      state: 'starting',
      terminalId: null,
      exitCode: null,
      unavailableReason: null,
      error: null
    };

    try {
      const modules = await loadGhosttyModules();
      if (signal.aborted) return;

      const currentSession = createTerminalSessionClient({
        transport: createSocketTerminalTransport(),
        onBytes(bytes): void {
          view?.write(bytes);
        },
        onSnapshot(next): void {
          snapshot = next;
        }
      });
      session = currentSession;

      view = makeTerminalView(
        modules,
        host,
        {
          onData(data): void {
            void currentSession.write(data);
          },
          onResize(cols, rows): void {
            measured = { cols, rows };
            if (resizeReady) void currentSession.resize(cols, rows);
          }
        },
        preferencesStore.theme
      );
      view.setVisible(true);
      view.fit();

      stopReconnect = socketConnectionStore.onReconnected(() => {
        void currentSession.reconnect();
      });

      const info = await currentSession.attach(buildStartRequest());
      if (signal.aborted) {
        if (!ownedId && info?.id) {
          void closeUnownedTerminalBestEffort(info.id);
        }
        return;
      }
      if (!info) return;

      view.fit();
      resizeReady = true;
      await currentSession.resize(measured.cols, measured.rows);
      if (signal.aborted) return;
      view.focus();

      sizes = new ResizeObserver(() => view?.fit());
      sizes.observe(host);
    } catch (cause) {
      if (signal.aborted) return;
      // Tear down partial runtime handles without disposing `scope` so Retry stays
      // visible and can launch a fresh attempt.
      cleanupRuntime();
      snapshot = {
        state: 'error',
        terminalId: null,
        exitCode: null,
        unavailableReason: null,
        error: cause instanceof Error ? cause.message : String(cause)
      };
    }
  }

  async function restart(): Promise<void> {
    if (scope.signal.aborted) return;
    const existingId = snapshot.terminalId;
    const signal = scope.next();
    cleanupRuntime();
    snapshot = {
      state: 'starting',
      terminalId: null,
      exitCode: null,
      unavailableReason: null,
      error: null
    };

    if (existingId) {
      const transport = createSocketTerminalTransport();
      try {
        await transport.close(existingId);
      } catch {
        // Best-effort cleanup of an ended or missing terminal before starting a replacement.
      }
      if (signal.aborted) return;
    }

    await start(signal);
  }

  function cleanupRuntime(): void {
    stopReconnect?.();
    stopReconnect = null;
    sizes?.disconnect();
    sizes = null;
    session?.dispose();
    session = null;
    view?.dispose();
    view = null;
    resizeReady = false;
  }

  function close(): void {
    const unownedTerminalId = !ownedId ? snapshot.terminalId : null;
    scope.dispose();
    cleanupRuntime();
    if (unownedTerminalId) {
      void closeUnownedTerminalBestEffort(unownedTerminalId);
    }
  }

  onMount(() => {
    void start(scope.next());
  });

  onDestroy(() => {
    close();
  });
</script>

<div class="terminal-surface" data-testid="workspace-terminal">
  <div class="terminal-host" bind:this={host}></div>
  {#if snapshot.state === 'ended'}
    <div class="terminal-ended-bar" data-testid="terminal-ended-bar">
      <span class="ended-label">{statusLabel}</span>
      {#if canRetry}
        <button type="button" class="restart-btn" onclick={() => void restart()}>
          Restart terminal
        </button>
      {/if}
    </div>
  {:else if snapshot.state !== 'ready'}
    <div
      class="terminal-status"
      class:error={snapshot.state === 'error'}
      class:warn={snapshot.state === 'unavailable' || snapshot.state === 'uncertain'}
    >
      <div class="terminal-status-inner">
        {#if snapshot.state === 'starting'}
          <span class="status-row"><WorkingSpinner size={12} /> {statusLabel}</span>
        {:else}
          <span>{statusLabel}</span>
          {#if canRetry}
            <button type="button" class="restart-btn" onclick={() => void restart()}>
              Retry
            </button>
          {/if}
        {/if}
      </div>
    </div>
  {/if}
</div>

<style>
  .terminal-surface {
    position: relative;
    display: flex;
    flex-direction: column;
    height: 100%;
    min-height: 0;
    overflow: hidden;
    background: var(--color-surface);
  }

  .terminal-host {
    position: relative;
    flex: 1;
    min-height: 0;
    width: 100%;
    box-sizing: border-box;
    padding: 6px 8px;
    overflow: hidden;
  }

  .terminal-ended-bar {
    flex: 0 0 auto;
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 10px;
    padding: 7px 10px;
    border-top: 1px solid var(--color-border);
    background: var(--color-rail);
    color: var(--color-text-2);
    font-size: 12px;
  }

  .ended-label {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .terminal-status {
    position: absolute;
    inset: 0;
    display: grid;
    place-items: center;
    background: color-mix(in srgb, var(--color-surface) 92%, transparent);
    color: var(--color-text-2);
    font-size: 12px;
    padding: 16px;
    text-align: center;
  }

  .terminal-status-inner {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 10px;
    max-width: 32ch;
  }

  .status-row {
    display: inline-flex;
    align-items: center;
    gap: 8px;
  }

  .terminal-status.error {
    color: var(--color-bad);
  }

  .terminal-status.warn {
    color: var(--color-attention);
  }

  .restart-btn {
    flex-shrink: 0;
    height: 26px;
    padding: 0 10px;
    border-radius: var(--radius-sm);
    border: 1px solid var(--color-field-border);
    background: var(--color-selected);
    color: var(--color-text);
    font-size: 12px;
    cursor: pointer;
  }

  .restart-btn:hover {
    background: var(--color-hover);
  }
</style>
