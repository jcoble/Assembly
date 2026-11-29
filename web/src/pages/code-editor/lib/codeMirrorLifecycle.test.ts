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
