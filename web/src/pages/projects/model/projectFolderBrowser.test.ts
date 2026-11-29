import assert from 'node:assert/strict';
import test from 'node:test';
import {
  createProjectFolderBrowser,
  type ProjectFolderListing
} from './projectFolderBrowser.ts';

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

test('createProjectFolderBrowser aborts superseded folder listing and drops late stale response', async () => {
  const first = deferred<ProjectFolderListing>();
  const second = deferred<ProjectFolderListing>();
  const signals: AbortSignal[] = [];

  const browser = createProjectFolderBrowser({
    createScope: makeTestAbortScope,
    listFolders: ({ path }, signal) => {
      signals.push(signal);
      return path === '/first' ? first.promise : second.promise;
    },
    checkFolderExists: async () => ({ exists: true })
  });

  const p1 = browser.list('local', '/first');
  const p2 = browser.list('local', '/second');

  assert.equal(signals[0].aborted, true);
  assert.equal(signals[1].aborted, false);

  second.resolve({ path: '/second', directories: ['/second/b'], truncated: false });
  first.resolve({ path: '/first', directories: ['/first/a'], truncated: false });

  const [res1, res2] = await Promise.all([p1, p2]);
  assert.deepEqual(res1, { status: 'aborted' });
  assert.deepEqual(res2, {
    status: 'ok',
    listing: { path: '/second', directories: ['/second/b'], truncated: false }
  });
});

test('createProjectFolderBrowser cancels in-flight folder checks on rapid typing and dispose', async () => {
  const check1 = deferred<{ exists: boolean }>();
  const check2 = deferred<{ exists: boolean }>();
  const signals: AbortSignal[] = [];

  const browser = createProjectFolderBrowser({
    createScope: makeTestAbortScope,
    listFolders: async () => ({ path: '/', directories: [], truncated: false }),
    checkFolderExists: ({ path }, signal) => {
      signals.push(signal);
      return path === '/a' ? check1.promise : check2.promise;
    }
  });

  const p1 = browser.check('local', '/a', '/a');
  const p2 = browser.check('local', '/ab', '/ab');

  assert.equal(signals[0].aborted, true);
  assert.equal(signals[1].aborted, false);

  browser.dispose();
  assert.equal(signals[1].aborted, true);

  check1.resolve({ exists: true });
  check2.resolve({ exists: false });

  const [r1, r2] = await Promise.all([p1, p2]);
  assert.deepEqual(r1, { status: 'aborted' });
  assert.deepEqual(r2, { status: 'aborted' });
});
