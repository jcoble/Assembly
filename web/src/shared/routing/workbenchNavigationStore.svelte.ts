import {
  type BottomDockId,
  type FullFrameScreenId,
  type NotionTaskOpenRequest,
  type RightPanelTabId,
  type SecondaryTab,
  type SecondaryTabKind,
  type SecondaryTabPayload,
  type SessionJumpRequest,
  type UtilityPopoverId
} from './workbenchRoutes';
import { workbenchTargetKey, type WorkbenchTarget } from './workbenchTarget';

function dedupeKeyFor(kind: SecondaryTabKind, payload?: SecondaryTabPayload): string | null {
  const targetKey = payload?.target ? workbenchTargetKey(payload.target) : 'active';
  if (kind === 'code-editor' && payload?.path) return `code-editor:${targetKey}:${payload.path}`;
  if (kind === 'web-browser' && payload?.url) return `web-browser:${payload.url}`;
  if (kind === 'pull-requests' && payload?.number !== undefined) {
    const repoKey = payload.repo?.trim().toLowerCase() || targetKey;
    return `pull-requests:${repoKey}:${payload.number}`;
  }
  if (kind === 'git-changes' || kind === 'git-history' || kind === 'pull-requests') {
    return `${kind}:${targetKey}`;
  }
  return null;
}

class WorkbenchNavigationStore {
  activeRightTab = $state<RightPanelTabId>('file-explorer');
  rightPanelOpen = $state<boolean>(true);

  secondaryTabs = $state<SecondaryTab[]>([]);
  activeSecondaryTabId = $state<string | null>(null);
  secondaryExpanded = $state<boolean>(false);

  fullFrameScreen = $state<FullFrameScreenId | null>(null);
  settingsSection = $state<string | null>(null);
  openUtility = $state<UtilityPopoverId | null>(null);
  bottomDock = $state<BottomDockId | null>(null);

  selectSessionRequest = $state<SessionJumpRequest | null>(null);
  notionTaskRequest = $state<NotionTaskOpenRequest | null>(null);
  #jumpSeq = 0;
  #notionSeq = 0;

  get hasSecondaryPane(): boolean {
    return this.secondaryTabs.length > 0 && this.activeSecondaryTabId !== null;
  }

  get activeSecondaryTab(): SecondaryTab | null {
    if (!this.activeSecondaryTabId) return null;
    return this.secondaryTabs.find((t) => t.id === this.activeSecondaryTabId) ?? null;
  }

  selectRightTab(tab: RightPanelTabId): void {
    this.activeRightTab = tab;
    this.rightPanelOpen = true;
    this.secondaryExpanded = false;
  }

  toggleRightPanel(): void {
    if (this.secondaryExpanded) {
      this.secondaryExpanded = false;
      this.rightPanelOpen = true;
      return;
    }
    this.rightPanelOpen = !this.rightPanelOpen;
  }

  closeRightPanel(): void {
    this.rightPanelOpen = false;
  }

  openSecondaryTab(kind: SecondaryTabKind, title: string, payload?: SecondaryTabPayload): void {
    this.fullFrameScreen = null;
    const key = dedupeKeyFor(kind, payload);
    if (key) {
      const existing = this.secondaryTabs.find((t) => t.id === key);
      if (existing) {
        existing.payload = payload ?? existing.payload;
        this.activeSecondaryTabId = existing.id;
        return;
      }
    }
    const id = key ?? `${kind}:${Date.now()}-${Math.random().toString(36).slice(2, 6)}`;
    this.secondaryTabs = [...this.secondaryTabs, { id, kind, title, payload }];
    this.activeSecondaryTabId = id;
  }

  openFile(args: { target?: WorkbenchTarget | null; path: string; line?: number }): void {
    const label = args.path.split('/').pop() || args.path;
    this.openSecondaryTab('code-editor', label, args);
  }

  openDiff(args: { target?: WorkbenchTarget | null; scope?: string; path?: string }): void {
    this.openSecondaryTab('git-changes', 'Changes', args);
  }

  openPullRequest(args: {
    target?: WorkbenchTarget | null;
    number: number;
    repo?: string;
    url?: string;
    title?: string;
  }): void {
    this.openSecondaryTab('pull-requests', args.title ?? `PR #${args.number}`, args);
  }

  openBrowser(url: string): void {
    let label = url;
    try {
      label = new URL(url).hostname || url;
    } catch {
      // Keep raw URL when not parseable.
    }
    this.openSecondaryTab('web-browser', label, { url });
  }

  openNotionTask(args: { taskId?: string | null; url?: string | null }): void {
    this.fullFrameScreen = null;
    this.selectRightTab('notion-tasks');
    this.notionTaskRequest = { seq: ++this.#notionSeq, taskId: args.taskId ?? null, url: args.url ?? null };
  }

  clearNotionTaskRequest(seq: number): void {
    if (this.notionTaskRequest?.seq === seq) {
      this.notionTaskRequest = null;
    }
  }

  selectSecondaryTab(id: string): void {
    this.fullFrameScreen = null;
    this.activeSecondaryTabId = id;
  }

  closeSecondaryTab(id: string): void {
    const idx = this.secondaryTabs.findIndex((t) => t.id === id);
    if (idx < 0) return;
    const next = this.secondaryTabs.filter((t) => t.id !== id);
    this.secondaryTabs = next;
    if (this.activeSecondaryTabId === id) {
      this.activeSecondaryTabId = next[Math.min(idx, next.length - 1)]?.id ?? null;
    }
    if (next.length === 0) {
      this.secondaryExpanded = false;
    }
  }

  toggleSecondaryExpanded(): void {
    this.secondaryExpanded = !this.secondaryExpanded;
  }

  openFullFrame(screen: FullFrameScreenId | null, section?: string | null): void {
    this.fullFrameScreen = screen;
    this.settingsSection = section ?? null;
  }

  toggleFullFrame(screen: FullFrameScreenId): void {
    this.fullFrameScreen = this.fullFrameScreen === screen ? null : screen;
  }

  toggleUtility(id: UtilityPopoverId): void {
    this.openUtility = this.openUtility === id ? null : id;
  }

  closeUtility(): void {
    this.openUtility = null;
  }

  toggleBottomDock(id: BottomDockId): void {
    this.bottomDock = this.bottomDock === id ? null : id;
  }

  jumpToSession(args: { id: string; machine?: string | null; title?: string | null }): void {
    this.fullFrameScreen = null;
    this.secondaryExpanded = false;
    this.selectSessionRequest = { seq: ++this.#jumpSeq, ...args };
  }
}

export const workbenchNavigationStore = new WorkbenchNavigationStore();
