/**
 * Typed `.NET` WebSocket wrappers for `Assembly.Infrastructure/GitHub/GitHubCalls.cs`.
 *
 * `GitHubJson.cs` sets `UnmappedMemberHandling = Disallow`, so request payloads send ONLY
 * exact camelCase fields declared on the C# records.
 */

import { socketClient, type SocketCallOptions } from '../socket/socketClient';
import type { TopicEvent } from '../socket/socketFrames';

export interface GitHubSettingsViewDto {
  login: string;
  hasToken: boolean;
  generation: number;
  state: string;
  error: string | null;
  pendingAttemptId?: string | null;
}

export interface GitHubOAuthStartDto {
  operationId: string;
  authorizationUrl: string;
  state: string;
  userCode?: string | null;
  intervalSeconds?: number;
}

export async function fetchGitHubSettings(
  options: SocketCallOptions = {}
): Promise<GitHubSettingsViewDto> {
  return await socketClient.call<GitHubSettingsViewDto>('github', 'settings', {}, options);
}

export async function beginGitHubOAuth(
  options: SocketCallOptions = {}
): Promise<GitHubOAuthStartDto> {
  return await socketClient.call<GitHubOAuthStartDto>('github', 'oauthBegin', {}, options);
}

export async function cancelGitHubOAuth(
  operationId: string,
  options: SocketCallOptions = {}
): Promise<void> {
  await socketClient.call<Record<string, never>>(
    'github',
    'oauthCancel',
    { operationId },
    options
  );
}

export async function signOutGitHub(
  options: SocketCallOptions = {}
): Promise<GitHubSettingsViewDto> {
  return await socketClient.call<GitHubSettingsViewDto>('github', 'signOut', {}, options);
}

export function subscribeGitHubSettings(
  listener: (event: TopicEvent<GitHubSettingsViewDto>) => void
): () => void {
  return socketClient.subscribe<GitHubSettingsViewDto>('github-settings', listener);
}
