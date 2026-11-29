import { engineStreamStore, type EngineItem } from '@/shared/api';
import { sessionKeyId, type SessionKey } from './sessionSummary';

export function needsForSession(session: SessionKey): EngineItem[] {
  const targetKey = sessionKeyId(session);
  return engineStreamStore.topicItems('needs_me').filter((item) => {
    const sid = item.value.sessionId;
    if (typeof sid === 'string' && sessionKeyId({ machine: item.key.machine, id: sid }) === targetKey) {
      return true;
    }
    const addrMachine = item.value.addresseeMachine;
    const addrSession = item.value.addresseeSessionId;
    if (typeof addrMachine === 'string' && typeof addrSession === 'string') {
      return sessionKeyId({ machine: addrMachine, id: addrSession }) === targetKey;
    }
    return false;
  });
}

export function childrenOfSession(parent: SessionKey): EngineItem[] {
  const targetKey = sessionKeyId(parent);
  return engineStreamStore.topicItems('sessions').filter((item) => {
    const parentId = item.value.parentId;
    const parentMachine = item.value.parentMachine;
    return (
      typeof parentId === 'string' &&
      typeof parentMachine === 'string' &&
      sessionKeyId({ machine: parentMachine, id: parentId }) === targetKey
    );
  });
}
