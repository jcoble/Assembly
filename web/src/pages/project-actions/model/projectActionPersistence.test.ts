import assert from 'node:assert/strict';
import test from 'node:test';
import { STORAGE_WRITE_FAILED_MESSAGE } from './projectActionDefinitions.ts';
import { persistProjectActionPreference } from './projectActionPersistence.ts';

test('Kind 2: superseded aborted preference save does not trigger storage failure banner', async () => {
  const abortError = new DOMException('Request superseded', 'AbortError');
  let notice: string | null = null;

  const ok = await persistProjectActionPreference({
    async write() {
      throw abortError;
    },
    isAbortError: (err) => err === abortError,
    getNotice: () => notice,
    setNotice: (next) => {
      notice = next;
    }
  });

  assert.equal(ok, true);
  assert.equal(notice, null);
});

test('Kind 2: real preference save failure sets storage error banner and subsequent success clears only that banner', async () => {
  let notice: string | null = null;

  const failed = await persistProjectActionPreference({
    async write() {
      throw new Error('database is locked');
    },
    isAbortError: () => false,
    getNotice: () => notice,
    setNotice: (next) => {
      notice = next;
    }
  });

  assert.equal(failed, false);
  assert.equal(notice, STORAGE_WRITE_FAILED_MESSAGE);

  const recovered = await persistProjectActionPreference({
    async write() {
      // Succeeds on retry.
    },
    isAbortError: () => false,
    getNotice: () => notice,
    setNotice: (next) => {
      notice = next;
    }
  });

  assert.equal(recovered, true);
  assert.equal(notice, null);

  // Unrelated user-facing notices (such as a kill confirmation) are preserved across saves.
  notice = 'Asked process 4242 to stop.';
  await persistProjectActionPreference({
    async write() {},
    isAbortError: () => false,
    getNotice: () => notice,
    setNotice: (next) => {
      notice = next;
    }
  });
  assert.equal(notice, 'Asked process 4242 to stop.');
});
