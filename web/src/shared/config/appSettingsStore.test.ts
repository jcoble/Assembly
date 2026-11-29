import assert from 'node:assert/strict';
import test from 'node:test';
import {
  SettingsPersistenceCoordinator,
  defaultSettings,
  type Settings
} from './appSettingsSchema.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (error: Error) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

test('a local mutation before hydration is preserved and flushed rather than overwritten by a late preferences snapshot', async () => {
  const writes: Settings[] = [];
  const coordinator = new SettingsPersistenceCoordinator(async (snapshot) => {
    writes.push(structuredClone(snapshot));
  });

  const local = defaultSettings();
  local.appearance.themeId = 'houston';
  coordinator.noteLocalMutation();

  const reconciled = coordinator.reconcileRemote(
    { appearance: { themeId: 'dracula' }, editor: { fontSize: 18 } },
    'assembly',
    local
  );

  assert.equal(reconciled.apply, null, 'late initial snapshot must not overwrite local edit');
  assert.equal(reconciled.flushLocal, true, 'local edit must be queued to flush once hydrated');

  const result = await coordinator.persist(local);
  assert.equal(result.saved, true);
  assert.equal(result.error, null);
  assert.equal(writes.length, 1);
  assert.equal(writes[0].appearance.themeId, 'houston');

  // Echo from the backend matching what we wrote must not re-apply or re-flush.
  const echo = coordinator.reconcileRemote(writes[0], 'houston', local);
  assert.equal(echo.apply, null);
  assert.equal(echo.flushLocal, false);
  coordinator.dispose();
});

test('overlapping rapid saves cancel the superseded AbortSignal and commit the latest snapshot', async () => {
  const signals: AbortSignal[] = [];
  const gates = [deferred<void>(), deferred<void>()];
  const committed: number[] = [];

  const coordinator = new SettingsPersistenceCoordinator(async (snapshot, { signal }) => {
    const idx = signals.length;
    signals.push(signal);
    await gates[idx].promise;
    if (!signal.aborted) {
      committed.push(snapshot.appearance.appFontSize);
    }
  });

  const initial = defaultSettings();
  coordinator.reconcileRemote(null, null, initial);

  const first = defaultSettings();
  first.appearance.appFontSize = 15;
  const second = defaultSettings();
  second.appearance.appFontSize = 17;

  const p1 = coordinator.persist(first);
  const p2 = coordinator.persist(second);

  assert.equal(signals[0].aborted, true, 'first in-flight save must be aborted by superseding save');
  assert.equal(signals[1].aborted, false, 'latest save signal stays active');

  gates[0].resolve();
  gates[1].resolve();
  const [r1, r2] = await Promise.all([p1, p2]);

  assert.equal(r1.saved, false);
  assert.equal(r2.saved, true);
  assert.deepEqual(committed, [17]);
  coordinator.dispose();
});
