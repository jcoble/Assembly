import assert from 'node:assert/strict';
import test from 'node:test';

import {
  liveShapes,
  scaleShapes,
  shapeAtPoint,
  type PlacedAnnotationShape
} from './annotationComposite.ts';
import {
  addAnnotation,
  composeMarks,
  numberAnnotations,
  removeAnnotation,
  type BrowserAnnotation
} from './annotationList.ts';
import { normalizeBrowserUrl } from './normalizeBrowserUrl.ts';
import { createBrowserModel } from '../model/webBrowserModel.ts';

function sampleAnnotation(id: string, x: number, y: number): BrowserAnnotation {
  return {
    id,
    box: { kind: 'region', x, y, width: 40, height: 24 },
    pin: { x, y },
    label: '',
    tag: 'div',
    selector: `#${id}`,
    role: 'region',
    accessibleName: null,
    textSnippet: null,
    classes: []
  };
}

test('normalizeBrowserUrl expands loopback shorthands and rejects credentials or unsafe schemes', () => {
  assert.equal(normalizeBrowserUrl(':5177'), 'http://localhost:5177/');
  assert.equal(normalizeBrowserUrl('localhost:5177/app'), 'http://localhost:5177/app');
  assert.equal(normalizeBrowserUrl('[::1]:8080/health'), 'http://[::1]:8080/health');
  assert.equal(normalizeBrowserUrl('example.com/docs'), 'https://example.com/docs');
  assert.equal(normalizeBrowserUrl('file:///tmp/report.html'), 'file:///tmp/report.html');

  // Security edge cases: embedded credentials, remote file hosts, and non-web schemes must be rejected.
  assert.equal(normalizeBrowserUrl('https://user:pass@example.com'), '');
  assert.equal(normalizeBrowserUrl('file://evil-host/etc/passwd'), '');
  assert.equal(normalizeBrowserUrl('javascript:alert(1)'), '');
  assert.equal(normalizeBrowserUrl('data:text/html,<h1>hi</h1>'), '');
  assert.equal(normalizeBrowserUrl('/etc/passwd'), '');
});

test('annotation hit-testing, renumbering, and scaling handle overlapping shapes and degenerate strokes', () => {
  let list: BrowserAnnotation[] = [];
  list = addAnnotation(list, sampleAnnotation('a1', 10, 10));
  list = addAnnotation(list, sampleAnnotation('a2', 20, 15));
  list = removeAnnotation(list, 'a1');
  const numbered = numberAnnotations(list);
  assert.deepEqual(
    numbered.map((item) => ({ id: item.id, number: item.number })),
    [{ id: 'a2', number: 1 }]
  );

  const strokes: PlacedAnnotationShape[] = [
    { id: 'dot', shape: { kind: 'stroke', points: [{ x: 5, y: 5 }] } },
    {
      id: 'line',
      shape: {
        kind: 'stroke',
        points: [
          { x: 0, y: 0 },
          { x: 100, y: 0 }
        ]
      }
    }
  ];
  const composed = liveShapes(composeMarks(list, strokes), new Set());
  assert.deepEqual(
    composed.map((item) => item.id),
    ['a2', 'line']
  );

  // Topmost shape wins hit-testing; stroke tolerance catches nearby points.
  assert.equal(shapeAtPoint(composed, 50, 5), 'line');
  assert.equal(shapeAtPoint(composed, 25, 25), 'a2');

  const scaled = scaleShapes(
    composed.map((item) => item.shape),
    { width: 200, height: 100 },
    { width: 400, height: 300 }
  );
  assert.deepEqual(scaled[0], {
    kind: 'region',
    x: 40,
    y: 45,
    width: 80,
    height: 72
  });
});

test('webBrowserModel rejects stale element selections after tab navigation advances generation', () => {
  const model = createBrowserModel();
  const tab = model.createBrowserTab({ url: 'https://example.com/a' });
  const staleGeneration = tab.generation;

  model.beginBrowserElementPicker('annotation');
  model.navigateActiveBrowserTab('https://example.com/b');

  assert.throws(
    () =>
      model.acceptBrowserElementSelection({
        generation: staleGeneration,
        url: 'https://example.com/a',
        title: 'A',
        selector: '#old-btn'
      }),
    /stale/i
  );
});
