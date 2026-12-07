import type { ProviderCatalogAgent, ProviderRecord } from '@/entities/provider';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';
import type {
  PresenceKind,
  RailCursor,
  RailEntry,
  RailListItem,
  RailView,
  SessionMarkState
} from './sessionRailView';

export function isProjectDoneShelf(view: RailView): boolean {
  return view.groupBy.project && !view.groupBy.status;
}

export function isSectionFolded(section: string, folded: readonly string[], view: RailView): boolean {
  if (section === 'done' && isProjectDoneShelf(view)) {
    return !folded.includes('+done');
  }
  return folded.includes(section);
}

export function toRailListItems(
  entries: readonly RailEntry[],
  folded: readonly string[],
  view: RailView
): RailListItem[] {
  return entries.map((entry) => {
    if (entry.kind === 'section') {
      return {
        kind: 'section',
        key: entry.sessionId,
        foldKey: entry.section,
        label: entry.group,
        count: entry.count,
        folded: isSectionFolded(entry.section, folded, view)
      };
    }
    if (entry.kind === 'project') {
      const foldKey = entry.sessionId.startsWith('project:')
        ? entry.sessionId.slice('project:'.length)
        : entry.sessionId;
      return {
        kind: 'project',
        key: entry.sessionId,
        foldKey,
        label: entry.group,
        repoUrl: entry.repoUrl,
        machines: entry.machines ?? [],
        count: entry.count,
        folded: folded.includes(foldKey)
      };
    }
    return { kind: 'session', key: entry.sessionId, entry };
  });
}

export function cursorForEntry(entry: RailEntry, view: RailView): RailCursor {
  const inProject = view.groupBy.project && !entry.needsYou && entry.header !== 0;
  return {
    section: entry.sectionIndex,
    group: inProject ? entry.group : '',
    repoUrl: inProject ? entry.repoUrl : '',
    header: entry.header,
    ordering: entry.ordering
  };
}

export function presenceOf(entry: RailEntry): PresenceKind {
  if (entry.statusKind === 'failed') return 'failed';
  if (entry.needsYou) return 'needs_you';
  if (entry.running) return 'working';
  if (entry.failed) return 'failed';
  if (entry.completedAt !== null && entry.completedAt !== undefined) return 'done';
  if (entry.unread) return 'unread';
  return 'idle';
}

export function markStateOf(entry: RailEntry): SessionMarkState {
  if (entry.section === 'settled') return 'settled';
  return entry.completedAt !== null && entry.completedAt !== undefined ? 'done' : 'working';
}

export function markMovesFor(entry: RailEntry): { label: string; to: SessionMarkState }[] {
  const state = markStateOf(entry);
  if (state === 'working') {
    return [
      { label: 'Mark done', to: 'done' },
      { label: 'Settle', to: 'settled' }
    ];
  }
  if (state === 'done') {
    return [
      { label: 'Settle', to: 'settled' },
      { label: 'Back to working', to: 'working' }
    ];
  }
  return [
    { label: 'Unsettle', to: 'done' },
    { label: 'Back to working', to: 'working' }
  ];
}

export function statusLineOf(entry: RailEntry): string {
  if (entry.statusKind === 'need') return entry.statusText?.trim() ?? '';
  if (entry.statusKind === 'step') {
    const name = entry.statusText?.trim();
    const reason = entry.statusReason?.trim().replace(/_/g, ' ');
    if (name && reason) return `${name}: ${reason}`;
    return name || reason || '';
  }
  if (entry.statusKind === 'failed') {
    return entry.lastError ? `Stopped: ${entry.lastError}` : 'Stopped';
  }
  if (entry.statusKind === 'subagents') {
    const total = entry.subagentCount ?? 0;
    const done = entry.subagentDone ?? 0;
    return `Coordinating ${total} ${total === 1 ? 'sub-agent' : 'sub-agents'}, ${done} done`;
  }
  return '';
}

export function sessionDetailsLine(entry: RailEntry, offline: boolean): string {
  const parts: string[] = [];
  if (offline) parts.push('offline');
  if (entry.handle) parts.push(entry.handle);
  parts.push(entry.machine ?? getLocalMachineLabel());
  const loc = entry.branch?.trim() || entry.worktree?.trim();
  if (loc) parts.push(loc);
  return parts.join(' · ');
}

export function sessionDeepLink(sessionId: string, machine?: string | null): string {
  const base = `assembly://session/${encodeURIComponent(sessionId)}`;
  return machine ? `${base}?profile=${encodeURIComponent(machine)}` : base;
}

export interface ReadyProviderCheckInput {
  railAgentsCount: number;
  disabledIds: ReadonlySet<string>;
  records: readonly Pick<
    ProviderRecord,
    'id' | 'entityId' | 'authState' | 'installation' | 'checkedMs' | 'reason'
  >[];
  agentsByMachine: Readonly<Record<string, readonly ProviderCatalogAgent[]>>;
}

function isCustomOrigin(origin?: string | null): boolean {
  return origin === 'custom' || origin === 'openai';
}

export function hasAnyReadyProvider(input: ReadyProviderCheckInput): boolean {
  if (input.railAgentsCount > 0) return true;
  const { disabledIds, records, agentsByMachine } = input;
  const allAgents = Object.values(agentsByMachine).flat();

  for (const r of records) {
    if (disabledIds.has(r.id)) continue;
    if (r.authState === 'signed_in' || r.authState === 'signedIn') return true;
    const custom = allAgents.some((a) => a.id === r.id && isCustomOrigin(a.origin));
    const cleanReason = !r.reason || (custom && r.reason === 'version_unknown');
    if (
      r.authState === 'unverified' &&
      r.checkedMs !== null &&
      cleanReason &&
      r.installation === 'installed'
    ) {
      return true;
    }
  }

  for (const agent of allAgents) {
    if (disabledIds.has(agent.id)) continue;
    if (agent.isApiKey) {
      if (agent.hasKey !== false) return true;
      continue;
    }
    const matching = records.filter(
      (r) => r.id === agent.id || (agent.providerTargetId && r.entityId === agent.providerTargetId)
    );
    const blocked = matching.some(
      (r) =>
        r.authState === 'needs_sign_in' ||
        r.authState === 'needsSignIn' ||
        r.authState === 'could_not_check' ||
        r.authState === 'unsupported' ||
        r.installation === 'not_installed' ||
        r.installation === 'notInstalled'
    );
    if (!blocked) return true;
  }

  return false;
}
