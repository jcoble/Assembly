import assert from 'node:assert/strict';
import test from 'node:test';
import { shouldSkipOccluderStyle } from './chatOcclusion.ts';
import { parseHybridHostEvent } from './nativeHostIpc.ts';

test('parseHybridHostEvent parses openNeed with non-empty machine and id and rejects invalid payloads', () => {
  assert.deepEqual(
    parseHybridHostEvent({
      type: 'openNeed',
      machine: 'workbox-test',
      id: 'need-42'
    }),
    {
      type: 'openNeed',
      machine: 'workbox-test',
      id: 'need-42'
    }
  );

  for (const invalid of [
    { type: 'openNeed', machine: '', id: 'need-42' },
    { type: 'openNeed', machine: 'workbox-test', id: '' },
    { type: 'openNeed', machine: null, id: 'need-42' },
    { type: 'openNeed', machine: 'workbox-test', id: 42 },
    { type: 'openNeed', machine: 'workbox-test' },
    { type: 'openNeed', id: 'need-42' }
  ]) {
    assert.equal(parseHybridHostEvent(invalid), null);
  }
});

test('parseHybridHostEvent parses openSettings and chatFocused outbound GPUI events', () => {
  assert.deepEqual(parseHybridHostEvent({ type: 'openSettings', section: 'plugins' }), {
    type: 'openSettings',
    section: 'plugins'
  });
  assert.deepEqual(parseHybridHostEvent({ type: 'openSettings', section: 'connections' }), {
    type: 'openSettings',
    section: 'connections'
  });
  assert.equal(parseHybridHostEvent({ type: 'openSettings', section: '' }), null);
  assert.equal(parseHybridHostEvent({ type: 'openSettings', section: 123 }), null);
  assert.deepEqual(parseHybridHostEvent({ type: 'chatFocused' }), { type: 'chatFocused' });
});

test('shouldSkipOccluderStyle preserves occluders when bits-ui sets body pointer-events to none', () => {
  assert.equal(
    shouldSkipOccluderStyle({
      display: 'flex',
      visibility: 'visible',
      pointerEvents: 'none',
      inlinePointerEvents: '',
      bodyPointerEvents: 'none'
    }),
    false
  );

  assert.equal(
    shouldSkipOccluderStyle({
      display: 'flex',
      visibility: 'visible',
      pointerEvents: 'none',
      inlinePointerEvents: 'none',
      bodyPointerEvents: 'none'
    }),
    true
  );

  assert.equal(
    shouldSkipOccluderStyle({
      display: 'flex',
      visibility: 'visible',
      pointerEvents: 'none',
      inlinePointerEvents: '',
      bodyPointerEvents: 'auto'
    }),
    true
  );

  assert.equal(
    shouldSkipOccluderStyle({
      display: 'none',
      visibility: 'visible',
      pointerEvents: 'auto',
      inlinePointerEvents: '',
      bodyPointerEvents: 'none'
    }),
    true
  );
});
