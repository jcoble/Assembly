import { backendGap, socketClient, type TopicEvent } from '@/shared/api';
import type { RailArgs, RailChange, RailPage, SessionMarkState } from '../model/sessionRailView';

export async function fetchSessionRailPage(
  args: RailArgs,
  options: { signal?: AbortSignal } = {}
): Promise<RailPage> {
  return await socketClient.call<RailPage>('sessions', 'rail', { ...args }, {
    key: 'sessions/rail',
    signal: options.signal
  });
}

export async function markSessionState(
  sessionId: string,
  state: SessionMarkState,
  options: { signal?: AbortSignal } = {}
): Promise<{ ok?: boolean }> {
  return await socketClient.call<{ ok?: boolean }>(
    'sessions',
    'mark',
    { session: sessionId, state },
    { signal: options.signal }
  );
}

export function subscribeSessionRailInvalidations(
  listener: (event: TopicEvent<RailChange>) => void
): () => void {
  return socketClient.subscribe<RailChange>('sessionRail', listener);
}

export async function renameSession(_sessionId: string, _title: string): Promise<never> {
  return backendGap('sessions', 'rename', 'shell/components/sessionRowMenu.ts');
}

export async function setSessionPinned(_sessionId: string, _pinned: boolean): Promise<never> {
  return backendGap('sessions', 'setPinned', 'shell/components/sessionRowMenu.ts');
}

export async function moveSessionToProject(_sessionId: string, _projectId: string | null): Promise<never> {
  return backendGap('sessions', 'moveToProject', 'shell/components/sessionRowMenu.ts');
}

export async function setMainOrchestrator(_sessionId: string, _enabled: boolean): Promise<never> {
  return backendGap('sessions', 'setMainOrchestrator', 'shell/components/sessionRowMenu.ts');
}

export async function deleteSession(_sessionId: string): Promise<never> {
  return backendGap('sessions', 'delete', 'shell/components/sessionRowMenu.ts');
}

export async function fetchResumeCommand(_sessionId: string): Promise<never> {
  return backendGap('sessions', 'resumeCommand', 'shell/components/sessionRowMenu.ts');
}
