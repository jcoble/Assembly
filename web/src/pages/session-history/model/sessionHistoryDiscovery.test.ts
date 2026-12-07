import assert from 'node:assert/strict';
import test from 'node:test';
import type { ProjectRecord } from '@/entities/project';
import type { ProviderConversationDto } from '../api/sessionHistorySocket.ts';
import { sessionHistoryActions, sessionTranscriptImport } from './sessionHistoryActions.ts';
import {
  mapDotnetProviderConversations,
  resolveOwnedProjectGroup,
  scanAllHistorySources,
  type HistoryScanTransport
} from './sessionHistoryScan.ts';
import { buildSessionHistoryViewModel } from './sessionHistoryViewModel.ts';
import {
  buildSessionLibrary,
  type HistoryOwnedSession,
  type HistoryProviderSession
} from './sessionLibraryModel.ts';
import { createSessionLibraryService } from './sessionLibraryService.ts';

function sampleOwned(overrides: Partial<HistoryOwnedSession> = {}): HistoryOwnedSession {
  return {
    ownedId: 'owned-1',
    agent: 'claude',
    icon: 'icons/asterisk.svg',
    nativeSessionId: 'native-shared-1',
    cwd: '/Users/dev/work/Assembly',
    title: 'Owned Assembly session',
    latestTurnPreview: 'Done',
    projectGroupKey: 'repo:assembly',
    projectGroupLabel: 'Assembly',
    machine: 'local',
    model: 'claude-sonnet-4-6',
    branch: 'main',
    resumeCommand: null,
    state: 'background',
    runtimeState: 'idle',
    lastActivity: '2026-12-06T10:00:00.000Z',
    completedAt: '2026-12-06T10:00:00.000Z',
    settledAt: null,
    messageCount: null,
    subagentCount: 0,
    ...overrides
  };
}

function sampleProvider(overrides: Partial<HistoryProviderSession> = {}): HistoryProviderSession {
  return {
    id: 'native-shared-1',
    provider: 'claude',
    icon: 'icons/asterisk.svg',
    machine: 'local',
    projectPath: '/private/Users/dev/work/worktrees/Assembly/feat',
    projectGroupKey: 'repo:assembly',
    projectGroupLabel: 'Assembly',
    title: 'External CLI session',
    description: 'Agent: Finished scanning',
    model: 'claude-sonnet-4-6',
    branchHint: 'feat',
    lastActivity: '2026-12-06T10:05:00.000Z',
    messageCount: 6,
    logPath: '/Users/dev/.claude/projects/-repo/native-shared-1.jsonl',
    latestTurnPreview: 'Agent: Finished scanning',
    resumeCommands: ['cd /Users/dev/work/Assembly && claude --resume native-shared-1'],
    ...overrides
  };
}

test('Kind 2: buildSessionLibrary deduplicates owned and external sessions by (machine, provider, nativeSessionId) even when canonicalCwd differs', () => {
  const owned = [
    sampleOwned({
      ownedId: 'o1',
      machine: 'local',
      agent: 'Claude',
      nativeSessionId: 'shared-1',
      cwd: '/Users/dev/work/Assembly'
    }),
    sampleOwned({ ownedId: 'o-null-1', nativeSessionId: null, cwd: '/Users/dev/work/Assembly' }),
    sampleOwned({ ownedId: 'o-null-2', nativeSessionId: null, cwd: '/Users/dev/work/Assembly' })
  ];
  const available = [
    // Same (machine, provider, nativeSessionId) with symlink/worktree cwd variation -> deduped onto o1!
    sampleProvider({
      id: 'shared-1',
      provider: 'claude',
      machine: 'Local',
      projectPath: '/private/Users/dev/work/worktrees/Assembly/other'
    }),
    // Same nativeSessionId on a DIFFERENT machine -> kept!
    sampleProvider({
      id: 'shared-1',
      provider: 'claude',
      machine: 'workbox-test',
      projectPath: '/home/dev/work/Assembly'
    }),
    // Same nativeSessionId on a DIFFERENT provider -> kept!
    sampleProvider({
      id: 'shared-1',
      provider: 'codex',
      machine: 'local',
      projectPath: '/Users/dev/work/Assembly'
    })
  ];

  const records = buildSessionLibrary(owned, available);
  assert.equal(records.length, 5);

  const mergedOwned = records.find((r) => r.ownedId === 'o1');
  assert.ok(mergedOwned);
  assert.equal(mergedOwned.logPath, '/Users/dev/.claude/projects/-repo/native-shared-1.jsonl');
  assert.equal(
    mergedOwned.resumeCommand,
    'cd /Users/dev/work/Assembly && claude --resume native-shared-1'
  );

  // Null nativeSessionId owned rows stay distinct.
  assert.equal(records.filter((r) => r.ownedId?.startsWith('o-null-')).length, 2);

  // Distinct remote and codex external rows survive.
  const external = records.filter((r) => r.source === 'provider');
  assert.equal(external.length, 2);
  assert.ok(external.some((r) => r.machine === 'workbox-test' && r.provider === 'claude'));
  assert.ok(external.some((r) => r.machine === 'local' && r.provider === 'codex'));
});

test('Kind 2: mapDotnetProviderConversations matches registered projects by deepest root and uses deterministic folder:<cwd> fallback', () => {
  const projects: ProjectRecord[] = [
    {
      id: 'proj-root',
      machine: 'local',
      rootPath: '/home/dev/work',
      title: 'Workspace Root',
      repoKey: null
    },
    {
      id: 'proj-assembly',
      machine: 'local',
      rootPath: '/home/dev/work/Assembly',
      title: 'Assembly',
      repoKey: 'https://github.com/jcoble/Assembly'
    },
    {
      id: 'proj-remote',
      machine: 'workbox-test',
      rootPath: '/srv/repos/api',
      title: 'Remote API',
      repoKey: null
    }
  ];

  const dtos: ProviderConversationDto[] = [
    {
      nativeSessionId: 'c1',
      provider: 'claude',
      icon: 'icons/asterisk.svg',
      machine: 'local',
      transcriptPath: '/home/dev/.claude/projects/a/c1.jsonl',
      cwd: '/home/dev/work/Assembly/web/',
      title: 'Nested in Assembly',
      model: 'claude-sonnet-4-6',
      branchHint: 'main',
      updatedAtMs: 1765000000000,
      messageCount: 4,
      latestTurnPreview: 'Agent: Ready',
      resumeCommand: 'cd /home/dev/work/Assembly/web && claude --resume c1'
    },
    {
      nativeSessionId: 'c2',
      provider: 'codex',
      icon: 'icons/square-terminal.svg',
      machine: 'local',
      transcriptPath: '/home/dev/.codex/sessions/c2.jsonl',
      cwd: '/tmp/scratch-alpha/',
      title: 'Unregistered folder A',
      updatedAtMs: 1765000001000
    },
    {
      nativeSessionId: 'c3',
      provider: 'codex',
      icon: 'icons/square-terminal.svg',
      machine: 'local',
      transcriptPath: '/home/dev/.codex/sessions/c3.jsonl',
      cwd: '/tmp/scratch-beta',
      title: 'Unregistered folder B',
      updatedAtMs: 1765000002000
    },
    {
      nativeSessionId: 'r1',
      provider: 'claude',
      machine: 'workbox-test',
      transcriptPath: '/home/remote/.claude/projects/api/r1.jsonl',
      cwd: '/srv/repos/api',
      title: 'Remote API session',
      updatedAtMs: 1765000003000
    }
  ];

  const mapped = mapDotnetProviderConversations(dtos, projects);
  assert.equal(mapped.length, 4);

  // Deepest matching project wins for /home/dev/work/Assembly/web
  assert.equal(mapped[0].projectGroupKey, 'repo:https://github.com/jcoble/Assembly');
  assert.equal(mapped[0].projectGroupLabel, 'Assembly');

  // Unregistered folders get distinct folder:<canonicalCwd> keys instead of collapsing to 'none'
  assert.equal(mapped[1].projectGroupKey, 'folder:/tmp/scratch-alpha');
  assert.equal(mapped[1].projectGroupLabel, 'scratch-alpha');
  assert.equal(mapped[2].projectGroupKey, 'folder:/tmp/scratch-beta');
  assert.equal(mapped[2].projectGroupLabel, 'scratch-beta');
  assert.notEqual(mapped[1].projectGroupKey, mapped[2].projectGroupKey);

  // Remote project matches machine-scoped project record
  assert.equal(mapped[3].machine, 'workbox-test');
  assert.equal(mapped[3].projectGroupKey, 'project:proj-remote');
  assert.equal(mapped[3].projectGroupLabel, 'Remote API');
});

test('Kind 1: scanAllHistorySources scans provider conversations in parallel and falls back cleanly when backend returns not_found', async () => {
  const discovered: ProviderConversationDto = {
    nativeSessionId: 'ext-1',
    provider: 'claude',
    machine: 'local',
    transcriptPath: '/home/dev/.claude/projects/p/ext-1.jsonl',
    cwd: '/home/dev/work/Assembly',
    title: 'CLI debugging session',
    updatedAtMs: 1765000005000
  };

  let providerLimitSeen: number | undefined;
  const okTransport: HistoryScanTransport = {
    async fetchRail() {
      return { totals: { needs: 0 }, agents: ['claude'], sessions: [], next: null };
    },
    async fetchPage() {
      return { sessions: [], nextBefore: null, nextBeforeId: null };
    },
    async fetchProviderConversations(args) {
      providerLimitSeen = args.limit;
      return { sessions: [discovered], truncated: false };
    }
  };

  const ok = await scanAllHistorySources(okTransport);
  assert.equal(ok.aborted, false);
  assert.equal(providerLimitSeen, 200);
  assert.equal(ok.providerConversations.length, 1);
  assert.equal(ok.providerConversations[0].nativeSessionId, 'ext-1');

  // Older backend without sessions/listProviderConversations rejects with not_found -> graceful empty list.
  const olderBackendTransport: HistoryScanTransport = {
    async fetchRail() {
      return { totals: { needs: 0 }, agents: [], sessions: [], next: null };
    },
    async fetchPage() {
      return { sessions: [{ id: 'owned-old' }], nextBefore: null, nextBeforeId: null };
    },
    async fetchProviderConversations() {
      throw new Error("not_found: there's no call sessions/listProviderConversations");
    }
  };

  const fallback = await scanAllHistorySources(olderBackendTransport);
  assert.equal(fallback.aborted, false);
  assert.equal(fallback.pageItems.length, 2); // open + settled
  assert.deepEqual(fallback.providerConversations, []);
});

test('Kind 3: SessionLibraryService hydrates unimported local and remote external CLI sessions for History view-model and import actions', async () => {
  const owned = [sampleOwned({ ownedId: 's-owned', nativeSessionId: 'already-imported' })];
  const available = [
    sampleProvider({ id: 'already-imported', machine: 'local', title: 'Duplicate CLI copy' }),
    sampleProvider({
      id: 'ext-remote-1',
      provider: 'codex',
      machine: 'workbox-test',
      projectPath: '/home/dev/work/Assembly',
      projectGroupKey: 'folder:/home/dev/work/Assembly',
      projectGroupLabel: 'Assembly',
      title: 'Remote CLI session',
      logPath: '/home/dev/.codex/sessions/rollout-ext-remote-1.jsonl'
    })
  ];

  const service = createSessionLibraryService({
    getOwnedSessions: () => owned,
    getAvailableSessions: () => available
  });

  const records = await service.refresh();
  assert.equal(records.length, 2);

  const vm = buildSessionHistoryViewModel(records);
  assert.equal(vm.totalCount, 2);
  assert.equal(vm.showMachines, true);

  const externalRecord = records.find((r) => r.source === 'provider');
  assert.ok(externalRecord);
  const req = sessionTranscriptImport(externalRecord);
  assert.deepEqual(req, {
    provider: 'codex',
    nativeSessionId: 'ext-remote-1',
    transcriptPath: '/home/dev/.codex/sessions/rollout-ext-remote-1.jsonl',
    cwd: '/home/dev/work/Assembly',
    title: 'Remote CLI session',
    machine: 'workbox-test'
  });

  const actions = sessionHistoryActions(externalRecord);
  const resume = actions.find((a) => a.id === 'resume-assembly');
  assert.equal(resume?.enabled, true);
  assert.equal(resume?.label, 'Resume in Assembly');
});

test('Kind 2: remote owned session with null nativeSessionId deduplicates via ownedSessionId and enriches metadata with zero Resumable twins', () => {
  const owned: HistoryOwnedSession[] = [
    sampleOwned({
      ownedId: 'remote-owned-1',
      agent: 'codex',
      machine: 'workbox-test',
      nativeSessionId: null,
      cwd: '/home/blackcolours/notes-repo',
      title: 'Imported remote Codex session',
      projectGroupKey: 'folder:/home/blackcolours/notes-repo',
      projectGroupLabel: 'notes-repo',
      resumeCommand: null
    })
  ];

  const available = mapDotnetProviderConversations(
    [
      {
        nativeSessionId: '019c-remote-codex-id',
        provider: 'codex',
        icon: 'icons/square-terminal.svg',
        machine: 'workbox-test',
        ownedSessionId: 'remote-owned-1',
        transcriptPath: '/home/blackcolours/.codex/sessions/rollout-019c-remote-codex-id.jsonl',
        cwd: '/home/blackcolours/notes-repo',
        title: 'External remote Codex session',
        updatedAtMs: 1765000010000,
        latestTurnPreview: 'Agent: VERIFY-TSK1768-OK',
        resumeCommand: 'cd /home/blackcolours/notes-repo && codex resume 019c-remote-codex-id'
      }
    ],
    []
  );

  const records = buildSessionLibrary(owned, available);
  assert.equal(records.length, 1);
  assert.equal(records[0].source, 'owned');
  assert.equal(records[0].ownedId, 'remote-owned-1');
  assert.equal(records[0].nativeSessionId, '019c-remote-codex-id');
  assert.equal(
    records[0].logPath,
    '/home/blackcolours/.codex/sessions/rollout-019c-remote-codex-id.jsonl'
  );
  assert.equal(
    records[0].resumeCommand,
    'cd /home/blackcolours/notes-repo && codex resume 019c-remote-codex-id'
  );
  assert.equal(records.filter((r) => r.source === 'provider').length, 0);
});

test('Kind 2: owned session with filesystem-path repoUrl and external session in same unregistered folder share one project group', () => {
  const ownedGroup = resolveOwnedProjectGroup({
    machine: 'workbox-test',
    projectId: null,
    repoUrl: '/home/blackcolours/notes-repo/',
    groupLabel: 'notes-repo',
    cwd: '/home/blackcolours/notes-repo',
    projects: []
  });

  const externalMapped = mapDotnetProviderConversations(
    [
      {
        nativeSessionId: 'ext-notes-1',
        provider: 'codex',
        machine: 'workbox-test',
        transcriptPath: '/home/blackcolours/.codex/sessions/rollout-ext-notes-1.jsonl',
        cwd: '/home/blackcolours/notes-repo',
        title: 'Unimported CLI session in notes-repo',
        updatedAtMs: 1765000020000
      }
    ],
    []
  );

  assert.equal(ownedGroup.key, 'folder:/home/blackcolours/notes-repo');
  assert.equal(ownedGroup.label, 'notes-repo');
  assert.equal(externalMapped[0].projectGroupKey, ownedGroup.key);
  assert.equal(externalMapped[0].projectGroupLabel, ownedGroup.label);

  // Real git URLs keep repo:<url> grouping unchanged.
  const gitUrlGroup = resolveOwnedProjectGroup({
    machine: 'local',
    projectId: null,
    repoUrl: 'https://github.com/jcoble/Assembly.git',
    groupLabel: 'Assembly',
    cwd: '/home/dev/work/Assembly',
    projects: []
  });
  assert.equal(gitUrlGroup.key, 'repo:https://github.com/jcoble/Assembly.git');

  // Building the view-model yields ONE single notes-repo project group for both rows.
  const library = buildSessionLibrary(
    [
      sampleOwned({
        ownedId: 'owned-notes-1',
        agent: 'codex',
        machine: 'workbox-test',
        nativeSessionId: 'owned-native-notes-1',
        cwd: '/home/blackcolours/notes-repo',
        projectGroupKey: ownedGroup.key,
        projectGroupLabel: ownedGroup.label
      })
    ],
    externalMapped
  );
  const vm = buildSessionHistoryViewModel(library);
  assert.equal(vm.projects.length, 1);
  assert.equal(vm.projects[0].name, 'notes-repo');
  assert.equal(vm.projects[0].count, 2);
});
