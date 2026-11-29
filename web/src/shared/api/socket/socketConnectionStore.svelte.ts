/**
 * Reactive connection store & ref-counted lifecycle owner for `socketClient`.
 * Fires `onReconnected` on every `welcome` after the initial connect so stores can re-sync.
 */

import { socketClient } from './socketClient';
import type { ConnectionSnapshot, ConnectionStatus, WelcomeInfo } from './socketFrames';

class SocketConnectionStore {
  snapshot = $state<ConnectionSnapshot>(socketClient.getConnection());
  #leases = 0;
  #unsub: (() => void) | null = null;
  #seenConnected = false;
  #lastStatus: ConnectionStatus = 'waiting';
  readonly #reconnectListeners = new Set<() => void>();

  acquire(): () => void {
    this.#leases += 1;
    if (this.#leases === 1) {
      socketClient.start();
      this.#unsub = socketClient.onConnection((next) => {
        const becameConnected = next.status === 'connected' && this.#lastStatus !== 'connected';
        this.#lastStatus = next.status;
        this.snapshot = next;
        if (becameConnected) {
          if (this.#seenConnected) {
            for (const listener of this.#reconnectListeners) listener();
          } else {
            this.#seenConnected = true;
          }
        }
      });
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this.#leases = Math.max(0, this.#leases - 1);
      if (this.#leases === 0) {
        this.#unsub?.();
        this.#unsub = null;
        this.#seenConnected = false;
        this.#lastStatus = 'waiting';
        socketClient.dispose();
      }
    };
  }

  onReconnected(listener: () => void): () => void {
    this.#reconnectListeners.add(listener);
    return () => this.#reconnectListeners.delete(listener);
  }

  get status(): ConnectionStatus {
    return this.snapshot.status;
  }

  get welcome(): WelcomeInfo | null {
    return this.snapshot.welcome;
  }

  get localEngineMachine(): string | null {
    return this.snapshot.welcome?.engine ?? this.snapshot.welcome?.machine ?? null;
  }
}

export const socketConnectionStore = new SocketConnectionStore();
