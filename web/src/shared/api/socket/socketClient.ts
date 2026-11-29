/**
 * Singleton WebSocket transport client for Assembly.Desktop (`/socket`, `/socket/bulk`, `/socket/terminal`).
 * Push-only bootstrap via `watchBackendBootstrap`; zero polling timers.
 */

import { requestBackendPush } from '@/shared/native-host';
import { createBrowserBootstrapHost, watchBackendBootstrap } from './backendBootstrap.ts';
import { SocketChannel } from './socketChannel.ts';
import type {
  BackendBootstrap,
  ConnectionSnapshot,
  EngineStreamFrame,
  EngineSubscribeOptions,
  EngineSubscriptionHandle,
  SocketChannelKind,
  TopicEvent
} from './socketFrames.ts';

export interface SocketCallOptions {
  channel?: SocketChannelKind;
  /** Supersedes any prior in-flight call with the same key via `{ t: "cancel", id }`. */
  key?: string;
  signal?: AbortSignal;
}

export interface SocketSubscribeOptions {
  key?: string;
  channel?: 'main' | 'terminal';
}

export class SocketClient {
  #seqId = 0;
  #bootstrap: BackendBootstrap | null = null;
  #snapshot: ConnectionSnapshot = {
    status: 'waiting',
    welcome: null,
    error: null,
    port: null
  };
  readonly #statusListeners = new Set<(snapshot: ConnectionSnapshot) => void>();
  readonly #main: SocketChannel;
  readonly #bulk: SocketChannel;
  readonly #terminal: SocketChannel;
  #bulkStarted = false;
  #terminalStarted = false;
  #stopBootstrap: (() => void) | null = null;

  constructor() {
    const nextId = () => ++this.#seqId;
    this.#main = new SocketChannel(
      (b) => b.url,
      nextId,
      (snap) => {
        this.#snapshot = snap;
        for (const listener of this.#statusListeners) listener(snap);
      }
    );
    this.#bulk = new SocketChannel((b) => b.bulkUrl, nextId);
    this.#terminal = new SocketChannel(
      (b) => b.terminalUrl ?? `ws://127.0.0.1:${b.port}/socket/terminal`,
      nextId
    );
  }

  start(): void {
    if (this.#stopBootstrap || typeof window === 'undefined') return;
    const host = createBrowserBootstrapHost(requestBackendPush);
    this.#stopBootstrap = watchBackendBootstrap((bootstrap) => {
      this.#applyBootstrap(bootstrap);
    }, host);
  }

  #applyBootstrap(bootstrap: BackendBootstrap): void {
    this.#bootstrap = bootstrap;
    this.#main.connect(bootstrap);
    if (this.#bulkStarted) this.#bulk.connect(bootstrap);
    if (this.#terminalStarted) this.#terminal.connect(bootstrap);
  }

  #ensureChannel(channel: 'bulk' | 'terminal'): SocketChannel {
    if (channel === 'bulk') {
      if (!this.#bulkStarted) {
        this.#bulkStarted = true;
        if (this.#bootstrap) this.#bulk.connect(this.#bootstrap);
      }
      return this.#bulk;
    }
    if (!this.#terminalStarted) {
      this.#terminalStarted = true;
      if (this.#bootstrap) this.#terminal.connect(this.#bootstrap);
    }
    return this.#terminal;
  }

  bulkGeneration(): number {
    return this.#bulk.getGeneration();
  }

  onConnection(listener: (snapshot: ConnectionSnapshot) => void): () => void {
    this.#statusListeners.add(listener);
    listener(this.#snapshot);
    return () => this.#statusListeners.delete(listener);
  }

  getConnection(): ConnectionSnapshot {
    return this.#snapshot;
  }

  async call<T>(
    feature: string,
    method: string,
    args: Record<string, unknown> = {},
    options: SocketCallOptions = {}
  ): Promise<T> {
    this.start();
    const channel: SocketChannelKind = options.channel ?? 'main';
    if (channel === 'bulk' || channel === 'terminal') {
      return await this.#ensureChannel(channel).call<T>(
        feature,
        method,
        args,
        options.signal,
        options.key
      );
    }
    return await this.#main.call<T>(feature, method, args, options.signal, options.key);
  }

  subscribe<T>(
    topic: string,
    listener: (event: TopicEvent<T>) => void,
    options: SocketSubscribeOptions = {}
  ): () => void {
    this.start();
    if (options.channel === 'terminal') {
      return this.#ensureChannel('terminal').subscribe<T>(topic, listener, options.key);
    }
    return this.#main.subscribe<T>(topic, listener, options.key);
  }

  subscribeEngine(
    options: EngineSubscribeOptions,
    listener: (frame: EngineStreamFrame) => void
  ): EngineSubscriptionHandle {
    this.start();
    return this.#main.subscribeEngine(options, listener);
  }

  dispose(): void {
    this.#stopBootstrap?.();
    this.#stopBootstrap = null;
    this.#main.dispose();
    this.#bulk.dispose();
    this.#terminal.dispose();
    this.#statusListeners.clear();
  }
}

export const socketClient = new SocketClient();
