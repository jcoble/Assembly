import type { RightPanelTabId, SecondaryTab } from './workbenchRoutes';

export interface SessionWorkbenchSnapshot {
  version: 1;
  navigation: {
    activeRightTab: RightPanelTabId;
    rightPanelOpen: boolean;
    secondaryTabs: SecondaryTab[];
    activeSecondaryTabId: string | null;
  };
  parts: Record<string, unknown>;
}

export interface SessionWorkbenchSnapshotParticipant {
  readonly id: string;
  capture: (targetKey: string) => unknown | undefined;
  restore: (targetKey: string, part: unknown) => void;
}

export function decodeWorkbenchSnapshot(raw: unknown): SessionWorkbenchSnapshot | null {
  if (!raw || typeof raw !== 'object') return null;
  const obj = raw as Record<string, unknown>;
  if (obj.version !== 1 || !obj.navigation || typeof obj.navigation !== 'object') return null;
  const nav = obj.navigation as Record<string, unknown>;
  return {
    version: 1,
    navigation: {
      activeRightTab: (typeof nav.activeRightTab === 'string'
        ? nav.activeRightTab
        : 'file-explorer') as RightPanelTabId,
      rightPanelOpen: typeof nav.rightPanelOpen === 'boolean' ? nav.rightPanelOpen : true,
      secondaryTabs: Array.isArray(nav.secondaryTabs) ? (nav.secondaryTabs as SecondaryTab[]) : [],
      activeSecondaryTabId:
        typeof nav.activeSecondaryTabId === 'string' ? nav.activeSecondaryTabId : null
    },
    parts: obj.parts && typeof obj.parts === 'object' ? (obj.parts as Record<string, unknown>) : {}
  };
}
