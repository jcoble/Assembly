/**
 * Singleton state for the top-layer opt-in US Proxy prompt modal opened when a live provider
 * turn fails with `region_blocked` or when the user clicks "Route via US Proxy…" on the notice.
 */

export interface UsProxyPromptTarget {
  sessionId: string;
  machine: string;
  machineLabel: string;
  isRemote: boolean;
  provider: string;
  providerName: string;
  icon: string | null;
}

class UsProxyPromptModalStore {
  target = $state<UsProxyPromptTarget | null>(null);

  open(next: UsProxyPromptTarget): void {
    this.target = next;
  }

  close(): void {
    this.target = null;
  }
}

export const usProxyPromptModalStore = new UsProxyPromptModalStore();
