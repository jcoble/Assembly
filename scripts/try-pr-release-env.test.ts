import assert from 'node:assert/strict';
import test from 'node:test';
import { buildReleaseLaunchEnv } from './try-pr-lib.ts';

test('buildReleaseLaunchEnv enables local remote fallback checkout without setting ASSEMBLY_DEV_CHECKOUT', () => {
  const env = buildReleaseLaunchEnv('/tmp/preview-wt', '/tmp/backend', {
    ASSEMBLY_DEV_CHECKOUT: '/stale',
    ASSEMBLY_WEBVIEW_URL: 'http://127.0.0.1:5180',
    ASSEMBLY_HYBRID_URL: 'http://127.0.0.1:5280',
  });
  assert.equal(env.ASSEMBLY_FALLBACK_REMOTE_CHECKOUT, '/tmp/preview-wt');
  assert.equal(env.ASSEMBLY_DEV_CHECKOUT, undefined);
  assert.equal(env.ASSEMBLY_WEBVIEW_URL, undefined);
  assert.equal(env.ASSEMBLY_HYBRID_URL, undefined);
});
