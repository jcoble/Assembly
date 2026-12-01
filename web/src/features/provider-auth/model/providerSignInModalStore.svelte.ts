/**
 * Singleton state for the top-layer Provider Sign-In modal opened from GPUI's
 * New Conversation `Sign in` action (or any blocked session) so it always renders
 * cleanly above Chat and the right workbench drawer.
 */

import type { ProviderSignInTarget } from './providerSignInTypes';

class ProviderSignInModalStore {
  target = $state<ProviderSignInTarget | null>(null);

  open(next: ProviderSignInTarget): void {
    this.target = next;
  }

  close(): void {
    this.target = null;
  }
}

export const providerSignInModalStore = new ProviderSignInModalStore();
