import assert from 'node:assert/strict';
import test from 'node:test';
import { hasAnyReadyProvider, sessionDeepLink } from './sessionRailListItems.ts';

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

test('hasAnyReadyProvider aligns with healthy unverified+installed records and agentsByMachine while respecting disabled & needs_sign_in', () => {
  assert.equal(
    hasAnyReadyProvider({
      railAgentsCount: 0,
      disabledIds: new Set(),
      records: [],
      agentsByMachine: { local: [] }
    }),
    false
  );

  // Healthy built-in like Antigravity: unverified + checkedMs !== null + installed + clean reason
  assert.equal(
    hasAnyReadyProvider({
      railAgentsCount: 0,
      disabledIds: new Set(),
      records: [
        {
          id: 'antigravity',
          entityId: 'antigravity/',
          authState: 'unverified',
          installation: 'installed',
          checkedMs: 1234,
          reason: null
        }
      ],
      agentsByMachine: { local: [{ id: 'antigravity', name: 'Antigravity', providerTargetId: 'antigravity/' }] }
    }),
    true
  );

  // Disabled or needs_sign_in only does not report ready
  assert.equal(
    hasAnyReadyProvider({
      railAgentsCount: 0,
      disabledIds: new Set(['antigravity']),
      records: [
        {
          id: 'claude',
          entityId: 'claude/',
          authState: 'needs_sign_in',
          installation: 'installed',
          checkedMs: 1234,
          reason: null
        },
        {
          id: 'antigravity',
          entityId: 'antigravity/',
          authState: 'unverified',
          installation: 'installed',
          checkedMs: 1234,
          reason: null
        }
      ],
      agentsByMachine: {
        local: [
          { id: 'claude', name: 'Claude Code', providerTargetId: 'claude/' },
          { id: 'antigravity', name: 'Antigravity', providerTargetId: 'antigravity/' }
        ]
      }
    }),
    false
  );
});
