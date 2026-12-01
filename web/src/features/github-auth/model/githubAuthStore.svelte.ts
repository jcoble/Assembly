/**
 * Shared ref-counted GitHub OAuth account store (`github-settings` push topic + deep-link callback).
 * Zero timers, zero polling, zero raw Promises: acquired while Settings or Pull Requests is open.
 */

import {
  fetchGitHubSettings,
  isSocketAbort,
  signOutGitHub,
  subscribeGitHubSettings,
  type GitHubSettingsViewDto
} from '@/shared/api';
import { createAbortScope } from '@/shared/lib';
import {
  abortGitHubOAuth,
  copyGitHubUserCode,
  finishGitHubOAuth,
  formatGitHubError,
  isGitHubConnected,
  openExternalGitHubUrl,
  startGitHubOAuth,
  subscribeGitHubOAuthCallback,
  type ActiveGitHubOAuthAttempt,
  type GitHubOAuthCallbackPayload
} from './githubOAuthModel';

class GitHubAuthStore {
  settings = $state<GitHubSettingsViewDto | null>(null);
  oauthAttempt = $state<ActiveGitHubOAuthAttempt | null>(null);
  codeCopied = $state(false);
  busy = $state(false);
  error = $state<string | null>(null);

  private refCount = 0;
  private unsubTopic: (() => void) | null = null;
  private unsubCallback: (() => void) | null = null;
  private readonly scope = createAbortScope();

  get connected(): boolean {
    return isGitHubConnected(this.settings);
  }

  get login(): string {
    return this.settings?.login ?? '';
  }

  get unauthorized(): boolean {
    return this.settings?.state === 'unauthorized';
  }

  acquire(): () => void {
    this.refCount += 1;
    if (this.refCount === 1) {
      this.start();
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this.refCount = Math.max(0, this.refCount - 1);
      if (this.refCount === 0) {
        this.stop();
      }
    };
  }

  private start(): void {
    this.unsubTopic = subscribeGitHubSettings((event) => {
      if (event.type === 'state') {
        const first = event.items[0]?.item ?? null;
        if (first) this.applySettings(first);
      } else if (event.type === 'change' && event.item) {
        this.applySettings(event.item);
      }
    });
    this.unsubCallback = subscribeGitHubOAuthCallback((payload) => {
      void this.handleCallback(payload);
    });
    void this.refresh();
  }

  private stop(): void {
    this.unsubTopic?.();
    this.unsubTopic = null;
    this.unsubCallback?.();
    this.unsubCallback = null;
    this.scope.next();
    if (this.oauthAttempt) {
      const active = this.oauthAttempt;
      this.oauthAttempt = null;
      void abortGitHubOAuth(active);
    }
    this.busy = false;
  }

  private applySettings(next: GitHubSettingsViewDto): void {
    this.settings = next;
    if (isGitHubConnected(next)) {
      this.oauthAttempt = null;
      this.codeCopied = false;
      this.error = null;
    } else if (next.state === 'unauthorized') {
      this.error = 'Your GitHub session expired or was revoked. Sign in again.';
    } else if (this.oauthAttempt && next.error) {
      this.oauthAttempt = null;
      this.codeCopied = false;
      this.error = formatGitHubError(next.error);
    }
  }

  async refresh(): Promise<void> {
    const signal = this.scope.next();
    try {
      const view = await fetchGitHubSettings({ signal });
      if (signal.aborted) return;
      this.applySettings(view);
    } catch (reason) {
      if (signal.aborted || isSocketAbort(reason)) return;
      this.error = formatGitHubError(reason);
    }
  }

  async beginSignIn(): Promise<void> {
    if (this.busy) return;
    this.busy = true;
    this.codeCopied = false;
    this.error = null;
    const signal = this.scope.next();
    try {
      const attempt = await startGitHubOAuth(signal);
      if (signal.aborted) {
        await abortGitHubOAuth(attempt);
        return;
      }
      this.oauthAttempt = attempt;
      this.busy = false;
      void this.awaitDeviceApproval(attempt, signal);
    } catch (reason) {
      if (!signal.aborted && !isSocketAbort(reason)) {
        this.error = formatGitHubError(reason);
      }
      this.busy = false;
    }
  }

  private async awaitDeviceApproval(
    attempt: ActiveGitHubOAuthAttempt,
    signal: AbortSignal
  ): Promise<void> {
    try {
      const connected = await finishGitHubOAuth(attempt, '', signal);
      if (signal.aborted || this.oauthAttempt?.operationId !== attempt.operationId) return;
      if (connected.state === 'pending') {
        // Owned .NET background poller stays active for the full RFC 8628 lifetime and pushes completion via github-settings.
        return;
      }
      this.oauthAttempt = null;
      this.codeCopied = false;
      this.applySettings(connected);
    } catch (reason) {
      if (signal.aborted || isSocketAbort(reason)) return;
      if (this.oauthAttempt?.operationId === attempt.operationId) {
        this.oauthAttempt = null;
        this.codeCopied = false;
        this.error = formatGitHubError(reason);
      }
    }
  }

  async copyCode(): Promise<void> {
    const code = this.oauthAttempt?.userCode;
    if (!code) return;
    this.codeCopied = await copyGitHubUserCode(code);
  }

  openAuthorizationAgain(): void {
    if (!this.oauthAttempt) return;
    openExternalGitHubUrl(this.oauthAttempt.authorizationUrl);
  }

  async cancelSignIn(): Promise<void> {
    const attempt = this.oauthAttempt;
    this.oauthAttempt = null;
    this.codeCopied = false;
    this.error = null;
    this.scope.next();
    await abortGitHubOAuth(attempt);
  }

  async signOut(): Promise<void> {
    if (this.busy) return;
    this.busy = true;
    this.error = null;
    const signal = this.scope.next();
    try {
      const cleared = await signOutGitHub({ signal });
      if (signal.aborted) return;
      this.oauthAttempt = null;
      this.applySettings(cleared);
    } catch (reason) {
      if (!signal.aborted && !isSocketAbort(reason)) {
        this.error = formatGitHubError(reason);
      }
    } finally {
      this.busy = false;
    }
  }

  private async handleCallback(payload: GitHubOAuthCallbackPayload): Promise<void> {
    const attempt = this.oauthAttempt;
    if (!attempt || attempt.state !== payload.state) return;
    this.busy = true;
    this.error = null;
    const signal = this.scope.next();
    try {
      const connected = await finishGitHubOAuth(attempt, payload.claimCode, signal);
      if (signal.aborted) return;
      this.oauthAttempt = null;
      this.applySettings(connected);
    } catch (reason) {
      if (!signal.aborted && !isSocketAbort(reason)) {
        this.oauthAttempt = null;
        this.error = formatGitHubError(reason);
      }
    } finally {
      this.busy = false;
    }
  }
}

export const githubAuthStore = new GitHubAuthStore();
