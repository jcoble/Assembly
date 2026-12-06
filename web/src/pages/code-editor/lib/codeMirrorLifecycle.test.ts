import assert from 'node:assert/strict';
import test from 'node:test';
import { createCodeMirrorLifecycleHost } from './codeMirrorLifecycle.ts';

function fakeView() {
  let destroyCount = 0;
  return {
    get destroyCount() {
      return destroyCount;
    },
    destroy() {
      destroyCount += 1;
    }
  };
}

test('createCodeMirrorLifecycleHost destroys EditorView on unmount and remount without double-destroy', () => {
  const host = createCodeMirrorLifecycleHost<ReturnType<typeof fakeView>, { doc: string }>(4);
  const first = fakeView();
  const second = fakeView();

  host.mount(first);
  assert.equal(host.view, first);
  assert.equal(host.destroyed, false);

  host.mount(second);
  assert.equal(first.destroyCount, 1, 'replacing view must destroy prior EditorView');
  assert.equal(second.destroyCount, 0);

  host.retainState('/repo/a.ts', { doc: 'a' }, '/repo/a.ts');
  host.rememberViewState('/repo/a.ts', { anchor: 3, head: 3, scrollTop: 40 });

  host.destroy();
  assert.equal(second.destroyCount, 1, 'unmount must destroy active EditorView');
  assert.equal(host.view, null);
  assert.equal(host.destroyed, true);
  assert.equal(host.retainedCount, 0);
  assert.equal(host.viewStateCount, 0);

  host.destroy();
  assert.equal(second.destroyCount, 1, 'repeated destroy must be idempotent');
});

test('createCodeMirrorLifecycleHost evicts oldest inactive tab states past cap while keeping active tab', () => {
  const host = createCodeMirrorLifecycleHost<ReturnType<typeof fakeView>, { doc: string }>(2);
  host.mount(fakeView());

  host.retainState('/repo/a.ts', { doc: 'a' }, '/repo/a.ts');
  host.rememberViewState('/repo/a.ts', { anchor: 1, head: 1, scrollTop: 10 });
  host.retainState('/repo/b.ts', { doc: 'b' }, '/repo/b.ts');
  host.rememberViewState('/repo/b.ts', { anchor: 2, head: 2, scrollTop: 20 });

  // Active path is still /repo/a.ts when /repo/c.ts arrives: /repo/b.ts (oldest non-active) must be evicted.
  const evicted = host.retainState('/repo/c.ts', { doc: 'c' }, '/repo/a.ts');
  assert.deepEqual(evicted, ['/repo/b.ts']);
  assert.equal(host.retainedCount, 2);
  assert.equal(host.getViewState('/repo/b.ts'), undefined, 'evicted tab must drop viewState too');
  assert.ok(host.takeState('/repo/a.ts'), 'active tab state must survive eviction');
  assert.ok(host.takeState('/repo/c.ts'), 'newest tab state must be retained');

  host.destroy();
});

test('createCodeMirrorLifecycleHost defaults to 8 retained tabs and guards zero/non-finite limits', () => {
  const host = createCodeMirrorLifecycleHost<ReturnType<typeof fakeView>, { doc: string }>();
  host.mount(fakeView());

  for (let i = 1; i <= 8; i += 1) {
    const path = `/repo/file-${i}.ts`;
    host.retainState(path, { doc: `doc-${i}` }, path);
    host.rememberViewState(path, { anchor: i, head: i, scrollTop: i * 10 });
  }
  assert.equal(host.retainedCount, 8);
  assert.equal(host.viewStateCount, 8);

  // Keeping file-1 active when file-9 arrives must evict file-2 (oldest inactive) from both maps.
  const evictedOnNinth = host.retainState('/repo/file-9.ts', { doc: 'doc-9' }, '/repo/file-1.ts');
  host.rememberViewState('/repo/file-9.ts', { anchor: 9, head: 9, scrollTop: 90 });
  assert.deepEqual(evictedOnNinth, ['/repo/file-2.ts']);
  assert.equal(host.retainedCount, 8);
  assert.equal(host.viewStateCount, 8);
  assert.equal(host.getViewState('/repo/file-2.ts'), undefined);
  assert.ok(host.getViewState('/repo/file-1.ts'), 'active tab viewState must survive eviction');

  // Retaining file-10 with file-10 active now evicts file-1 as the oldest inactive tab.
  const evictedOnTenth = host.retainState('/repo/file-10.ts', { doc: 'doc-10' }, '/repo/file-10.ts');
  host.rememberViewState('/repo/file-10.ts', { anchor: 10, head: 10, scrollTop: 100 });
  assert.deepEqual(evictedOnTenth, ['/repo/file-1.ts']);
  assert.equal(host.retainedCount, 8);
  assert.equal(host.viewStateCount, 8);
  assert.equal(host.getViewState('/repo/file-1.ts'), undefined);
  assert.ok(host.takeState('/repo/file-3.ts'), 'oldest surviving tab should still be present');
  host.destroy();

  // Zero cap never retains states or viewStates.
  const zeroHost = createCodeMirrorLifecycleHost<ReturnType<typeof fakeView>, { doc: string }>(0);
  assert.deepEqual(zeroHost.retainState('/repo/only.ts', { doc: 'only' }, '/repo/only.ts'), []);
  zeroHost.rememberViewState('/repo/only.ts', { anchor: 1, head: 1, scrollTop: 0 });
  assert.equal(zeroHost.retainedCount, 0);
  assert.equal(zeroHost.viewStateCount, 0);

  // Non-finite limit falls back to the 8-tab default so eviction cannot be silently disabled.
  const nanHost = createCodeMirrorLifecycleHost<ReturnType<typeof fakeView>, { doc: string }>(Number.NaN);
  for (let i = 1; i <= 10; i += 1) {
    const path = `/repo/nan-${i}.ts`;
    nanHost.retainState(path, { doc: `nan-${i}` }, path);
    nanHost.rememberViewState(path, { anchor: i, head: i, scrollTop: i });
  }
  assert.equal(nanHost.retainedCount, 8);
  assert.equal(nanHost.viewStateCount, 8);
});

test('createCodeMirrorLifecycleHost bounds viewStates via LRU and disposes state-only and viewState-only tabs', () => {
  const host = createCodeMirrorLifecycleHost<ReturnType<typeof fakeView>, { doc: string }>(3);

  host.rememberViewState('/repo/a.ts', { anchor: 1, head: 1, scrollTop: 10 });
  host.rememberViewState('/repo/b.ts', { anchor: 2, head: 2, scrollTop: 20 });
  host.rememberViewState('/repo/c.ts', { anchor: 3, head: 3, scrollTop: 30 });
  // Refresh /repo/a.ts so /repo/b.ts becomes least-recently-used.
  host.rememberViewState('/repo/a.ts', { anchor: 4, head: 4, scrollTop: 40 });
  host.rememberViewState('/repo/d.ts', { anchor: 5, head: 5, scrollTop: 50 });

  assert.equal(host.viewStateCount, 3, 'rememberViewState alone must not exceed retainedStateLimit');
  assert.equal(host.getViewState('/repo/b.ts'), undefined, 'oldest viewState must be evicted');
  assert.deepEqual(host.getViewState('/repo/a.ts'), { anchor: 4, head: 4, scrollTop: 40 });
  assert.deepEqual(host.getViewState('/repo/d.ts'), { anchor: 5, head: 5, scrollTop: 50 });

  host.disposeAllTabs();

  // State-only tab disposal must report true and clear states.
  host.retainState('/repo/state-only.ts', { doc: 's' }, '/repo/state-only.ts');
  assert.equal(host.disposeTab('/repo/state-only.ts'), true);
  assert.equal(host.retainedCount, 0);
  assert.equal(host.takeState('/repo/state-only.ts'), undefined);

  // ViewState-only tab (e.g. after takeState) disposal must report true and clear viewStates.
  host.retainState('/repo/view-only.ts', { doc: 'v' }, '/repo/view-only.ts');
  host.rememberViewState('/repo/view-only.ts', { anchor: 7, head: 7, scrollTop: 70 });
  assert.ok(host.takeState('/repo/view-only.ts'));
  assert.equal(host.disposeTab('/repo/view-only.ts'), true);
  assert.equal(host.viewStateCount, 0);
  assert.equal(host.getViewState('/repo/view-only.ts'), undefined);

  // Both state and viewState present, then absent on second dispose.
  host.retainState('/repo/both.ts', { doc: 'b' }, '/repo/both.ts');
  host.rememberViewState('/repo/both.ts', { anchor: 8, head: 8, scrollTop: 80 });
  assert.equal(host.disposeTab('/repo/both.ts'), true);
  assert.equal(host.retainedCount, 0);
  assert.equal(host.viewStateCount, 0);
  assert.equal(host.disposeTab('/repo/both.ts'), false);
});
