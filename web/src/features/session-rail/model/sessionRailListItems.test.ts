import assert from 'node:assert/strict';
import test from 'node:test';
import { sessionDeepLink } from './sessionRailListItems.ts';

test('sessionDeepLink uses ?profile= for remote sessions matching desktop external_urls::session_link', () => {
  assert.equal(sessionDeepLink('sess-42', null), 'assembly://session/sess-42');
  assert.equal(sessionDeepLink('sess-42', undefined), 'assembly://session/sess-42');
  assert.equal(
    sessionDeepLink('sess-42', 'workbox'),
    'assembly://session/sess-42?profile=workbox'
  );
  assert.equal(
    sessionDeepLink('sess/1', 'workbox test'),
    'assembly://session/sess%2F1?profile=workbox%20test'
  );
});
