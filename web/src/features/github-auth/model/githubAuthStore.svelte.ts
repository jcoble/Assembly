/**
 * Shared ref-counted GitHub OAuth account store (`github-settings` push topic).
 * Zero timers, zero frontend polling, zero raw Promises: acquired while Settings or Pull Requests is open.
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
  formatGitHubError,
  isGitHubConnected,
  openExternalGitHubUrl,
  reconcileGitHubSettings,
  shouldActivateAttempt,
  startGitHubOAuth,
  type ActiveGitHubOAuthAttempt
} from './githubOAuthModel';

class GitHubAuthStore {
  settings = $state<GitHubSettingsViewDto | null>(null);
  oauthAttempt = $state<ActiveGitHubOAuthAttempt | null>(null);
  codeCopied = $state(false);
  busy = $state(false);
  error = $state<string | null>(null);

  private refCount = 0;
  private unsubTopic: (() => void) | null = null;
  private readonly seenAttemptIds = new Set<string>();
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
    void this.refresh();
  }

  private stop(): void {
    this.unsubTopic?.();
    this.unsubTopic = null;
    this.scope.next();
    if (this.oauthAttempt) {
      const active = this.oauthAttempt;
      this.oauthAttempt = null;
      void abortGitHubOAuth(active);
    }
    this.seenAttemptIds.clear();
    this.codeCopied = false;
    this.busy = false;
  }

  private applySettings(next: GitHubSettingsViewDto): void {
    if (next.pendingAttemptId) {
      this.seenAttemptIds.add(next.pendingAttemptId);
    }
    const reconciled = reconcileGitHubSettings(
      {
        settings: this.settings,
        oauthAttempt: this.oauthAttempt,
        codeCopied: this.codeCopied,
        error: this.error
      },
      next
    );
    this.settings = next;
    this.oauthAttempt = reconciled.oauthAttempt;
    this.codeCopied = reconciled.codeCopied;
    this.error = reconciled.error;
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
      const { attempt, copied } = await startGitHubOAuth(signal);
      if (signal.aborted) {
        await abortGitHubOAuth(attempt);
        return;
      }
      if (shouldActivateAttempt(this.settings, this.seenAttemptIds, attempt)) {
        this.oauthAttempt = attempt;
        this.codeCopied = copied;
      }
    } catch (reason) {
      if (!signal.aborted && !isSocketAbort(reason)) {
        this.error = formatGitHubError(reason);
      }
    } finally {
      this.busy = false;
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
    this.codeCopied = false;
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
}

export const githubAuthStore = new GitHubAuthStore();
