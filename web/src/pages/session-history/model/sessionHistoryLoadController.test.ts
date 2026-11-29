import assert from 'node:assert/strict';
import test from 'node:test';
import { createSessionHistoryLoadController } from './sessionHistoryLoadController.ts';
import {
  buildSessionLibrary,
  type HistoryOwnedSession,
  type SessionLibraryRecord
} from './sessionLibraryModel.ts';
import { createSessionLibraryService } from './sessionLibraryService.ts';
import { buildSessionHistoryViewModel } from './sessionHistoryViewModel.ts';
import { scanAllHistorySources, type HistoryScanTransport } from './sessionHistoryScan.ts';
import type { HistoryRailCursorDto, HistoryRailEntryDto } from '../api/sessionHistorySocket.ts';

function makeTestAbortScope() {
  let controller = new AbortController();
  let disposed = false;
  return {
    get signal() {
      return controller.signal;
    },
    next() {
      controller.abort();
      controller = new AbortController();
      if (disposed) controller.abort();
      return controller.signal;
    },
    dispose() {
      disposed = true;
      controller.abort();
    }
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function sampleOwned(id: string, title: string, cwd: string): HistoryOwnedSession {
  return {
    ownedId: id,
    agent: 'codex',
    icon: 'icons/square-terminal.svg',
    nativeSessionId: `native-${id}`,
    cwd,
    title,
    latestTurnPreview: 'Done updating layout',
    projectGroupKey: 'repo:assembly',
    projectGroupLabel: 'Assembly',
    machine: 'local',
    model: 'gpt-5',
    branch: 'main',
    resumeCommand: null,
    state: 'background',
    runtimeState: 'idle',
    lastActivity: '2026-11-29T10:00:00Z',
    completedAt: '2026-11-29T10:00:00Z',
    settledAt: null,
    messageCount: 4,
    subagentCount: 0
  };
}

test('Kind 1: switching filter or session aborts in-flight project history load and discards stale response', async () => {
  const firstRead = deferred<SessionLibraryRecord[]>();
  const secondRead = deferred<SessionLibraryRecord[]>();
  const signals: AbortSignal[] = [];
  const released: number[] = [];

  const rec1 = buildSessionLibrary([sampleOwned('s1', 'First', '/repo/a')], [])[0];
  const rec2 = buildSessionLibrary([sampleOwned('s2', 'Second', '/repo/b')], [])[0];

  const controller = createSessionHistoryLoadController({
    createScope: makeTestAbortScope,
    refreshProject: async (keys, signal) => {
      signals.push(signal);
      return keys.has(rec1.key) ? await firstRead.promise : await secondRead.promise;
    },
    fetchProjectCheckouts: async () => ({ 'repo:assembly': [{ path: '/repo/a', branch: 'main' }] }),
    refreshCardDetail: async () => null,
    releaseKeys: (keys) => released.push(keys ? keys.size : -1)
  });

  const p1 = controller.loadProject({
    projectKey: 'repo:assembly',
    machine: 'local',
    keys: new Set([rec1.key])
  });

  // Filter/session change triggers cancelAll() before next load starts.
  controller.cancelAll();
  assert.equal(signals[0].aborted, true);

  const p2 = controller.loadProject({
    projectKey: 'repo:assembly',
    machine: 'local',
    keys: new Set([rec2.key])
  });
  assert.equal(signals[1].aborted, false);

  secondRead.resolve([rec2]);
  firstRead.resolve([rec1]);

  const [r1, r2] = await Promise.all([p1, p2]);
  assert.deepEqual(r1, { status: 'aborted' });
  assert.equal(r2.status, 'done');
  if (r2.status === 'done') {
    assert.equal(r2.outcome.state, 'ready');
    assert.equal(r2.outcome.records[0].ownedId, 's2');
  }
  assert.ok(released.length >= 2);
});

test('Kind 1: expanding a card uses an independent abort scope and does not cancel an in-flight project load', async () => {
  const projectGate = deferred<SessionLibraryRecord[]>();
  const card1Gate = deferred<SessionLibraryRecord | null>();
  const card2Gate = deferred<SessionLibraryRecord | null>();
  let projectSignal: AbortSignal | null = null;
  const detailSignals: AbortSignal[] = [];

  const rec1 = buildSessionLibrary([sampleOwned('s1', 'Card 1', '/repo/a')], [])[0];
  const rec2 = buildSessionLibrary([sampleOwned('s2', 'Card 2', '/repo/a')], [])[0];

  const controller = createSessionHistoryLoadController({
    createScope: makeTestAbortScope,
    refreshProject: async (_keys, signal) => {
      projectSignal = signal;
      return await projectGate.promise;
    },
    fetchProjectCheckouts: async () => ({}),
    refreshCardDetail: async (record, signal) => {
      detailSignals.push(signal);
      return record.key === rec1.key ? await card1Gate.promise : await card2Gate.promise;
    },
    releaseKeys: () => {}
  });

  const projectPromise = controller.loadProject({
    projectKey: 'repo:assembly',
    machine: 'local',
    keys: new Set([rec1.key, rec2.key])
  });
  const detail1Promise = controller.loadCardDetail(rec1);
  // Switching to card 2 aborts card 1, while project load stays alive!
  const detail2Promise = controller.loadCardDetail(rec2);

  assert.equal((projectSignal as AbortSignal | null)?.aborted, false);
  assert.equal(detailSignals[0].aborted, true);
  assert.equal(detailSignals[1].aborted, false);

  card1Gate.resolve(rec1);
  card2Gate.resolve({ ...rec2, firstPrompt: 'Hello from card 2' });
  projectGate.resolve([rec1, rec2]);

  const [projRes, d1, d2] = await Promise.all([projectPromise, detail1Promise, detail2Promise]);
  assert.equal(projRes.status, 'done');
  assert.deepEqual(d1, { status: 'aborted' });
  assert.equal(d2.status, 'done');
  if (d2.status === 'done') {
    assert.equal(d2.detail?.firstPrompt, 'Hello from card 2');
  }

  controller.dispose();
});

test('Kind 3: scripted engine/entities + session library service hydrates grouped project rows and card details', async () => {
  const owned = [sampleOwned('s1', 'Ship Wave 2C', '/work/Assembly')];
  const service = createSessionLibraryService({
    getOwnedSessions: () => owned,
    getAvailableSessions: () => [],
    readSessionEntities: async (ids) =>
      ids.map((id) => ({
        id,
        model: 'gpt-5-codex',
        branch: 'lane/wave2-tasks-context-history',
        folder: '/work/Assembly'
      })),
    readSessionEntity: async (id) => ({
      id,
      model: 'gpt-5-codex',
      branch: 'lane/wave2-tasks-context-history',
      folder: '/work/Assembly'
    })
  });

  const refreshed = await service.refresh(new Set(['owned:s1']));
  assert.equal(refreshed.length, 1);
  assert.equal(refreshed[0].model, 'gpt-5-codex');
  assert.equal(refreshed[0].owned?.branch, 'lane/wave2-tasks-context-history');

  const vm = buildSessionHistoryViewModel(refreshed);
  assert.equal(vm.totalCount, 1);
  assert.equal(vm.projects[0].name, 'Assembly');
  assert.equal(vm.projects[0].worktrees[0].rows[0].displayTitle, 'Ship Wave 2C');
});

test('Kind 2: owned sessions in the same folder and provider with null nativeSessionId are not collapsed', () => {
  const first: HistoryOwnedSession = { ...sampleOwned('s1', 'First fresh session', '/work/Assembly'), nativeSessionId: null };
  const second: HistoryOwnedSession = { ...sampleOwned('s2', 'Second fresh session', '/work/Assembly'), nativeSessionId: null };
  const records = buildSessionLibrary([first, second], []);
  assert.equal(records.length, 2);
  assert.deepEqual(
    records.map((record) => record.ownedId),
    ['s1', 's2']
  );
});

function sampleRailEntry(id: string): HistoryRailEntryDto {
  return {
    sessionId: id,
    kind: 'session',
    section: 'done',
    agent: 'codex',
    repoUrl: '',
    group: 'Assembly',
    count: 1,
    machines: ['local'],
    title: `Session ${id}`,
    machine: 'local',
    updatedAt: 1700000000000,
    running: false,
    failed: false,
    unread: false,
    icon: 'icons/square-terminal.svg',
    depth: 0
  };
}

test('Kind 2: sessionHistory scan follows multi-page sessions/page and sessions/rail cursors beyond 200 sessions and guards duplicate cursors', async () => {
  const railCursor1: HistoryRailCursorDto = {
    section: 1,
    group: 'Assembly',
    repoUrl: 'repo:assembly',
    header: 0,
    ordering: '200'
  };
  const railCursorsSeen: Array<HistoryRailCursorDto | null> = [];
  const pageCursorsSeen: Array<{ group: string; before?: number; beforeId?: string }> = [];

  const transport: HistoryScanTransport = {
    async fetchRail(args) {
      railCursorsSeen.push(args.after ?? null);
      if (!args.after) {
        return {
          totals: { needs: 0 },
          agents: ['codex'],
          sessions: Array.from({ length: 200 }, (_, i) => sampleRailEntry(`r-${i}`)),
          next: railCursor1
        };
      }
      // Return second page with same cursor to verify non-advancing cursor guard terminates cleanly.
      return {
        totals: { needs: 0 },
        agents: ['codex'],
        sessions: [sampleRailEntry('r-200'), sampleRailEntry('r-201')],
        next: railCursor1
      };
    },
    async fetchPage(args) {
      pageCursorsSeen.push({ group: args.group, before: args.before, beforeId: args.beforeId });
      if (args.group === 'open') {
        if (args.before === undefined) {
          return {
            sessions: Array.from({ length: 200 }, (_, i) => ({ id: `open-${i}` })),
            nextBefore: 1700000000100,
            nextBeforeId: 'open-199'
          };
        }
        return {
          sessions: [{ id: 'open-200' }, { id: 'open-201' }],
          nextBefore: null,
          nextBeforeId: null
        };
      }
      if (args.before === undefined) {
        return {
          sessions: Array.from({ length: 200 }, (_, i) => ({ id: `settled-${i}` })),
          nextBefore: 1699999999000,
          nextBeforeId: 'settled-199'
        };
      }
      // Repeat same cursor to verify duplicate cursor guard breaks without looping.
      return {
        sessions: [{ id: 'settled-200' }],
        nextBefore: 1699999999000,
        nextBeforeId: 'settled-199'
      };
    }
  };

  const result = await scanAllHistorySources(transport);
  assert.equal(result.aborted, false);
  assert.equal(result.railEntries.length, 202);
  assert.equal(result.pageItems.length, 403);
  assert.equal(railCursorsSeen.length, 2);
  assert.deepEqual(railCursorsSeen[1], railCursor1);
  assert.deepEqual(pageCursorsSeen, [
    { group: 'open', before: undefined, beforeId: undefined },
    { group: 'settled', before: undefined, beforeId: undefined },
    { group: 'open', before: 1700000000100, beforeId: 'open-199' },
    { group: 'settled', before: 1699999999000, beforeId: 'settled-199' }
  ]);
});

test('Kind 2: sessionHistory scan aborts cleanly mid-pagination without requesting subsequent pages', async () => {
  const controller = new AbortController();
  const page1Gate = deferred<void>();
  let railCalls = 0;
  let openCalls = 0;
  let settledCalls = 0;

  const transport: HistoryScanTransport = {
    async fetchRail() {
      railCalls += 1;
      await page1Gate.promise;
      return {
        totals: { needs: 0 },
        agents: [],
        sessions: [sampleRailEntry('r-0')],
        next: { section: 0, group: 'g', repoUrl: '', header: 0, ordering: '1' }
      };
    },
    async fetchPage(args) {
      if (args.group === 'open') openCalls += 1;
      else settledCalls += 1;
      await page1Gate.promise;
      return {
        sessions: [{ id: `${args.group}-0` }],
        nextBefore: 1700000000000,
        nextBeforeId: `${args.group}-0`
      };
    }
  };

  const pending = scanAllHistorySources(transport, controller.signal);
  controller.abort();
  page1Gate.resolve();

  const result = await pending;
  assert.equal(result.aborted, true);
  assert.equal(railCalls, 1);
  assert.equal(openCalls, 1);
  assert.equal(settledCalls, 1);
});
