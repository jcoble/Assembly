import assert from 'node:assert/strict';
import test from 'node:test';

import { scaleShapes } from './annotationComposite.ts';
import {
  overlayPointToViewport,
  overlayRectToViewport,
  renderedImageBox,
  resolveViewportSize,
  thumbnailCropStyle,
  viewportPointToOverlay,
  viewportRectToOverlay
} from './annotationGeometry.ts';

function assertClose(actual: number, expected: number, label: string, eps = 1e-6): void {
  assert.ok(
    Math.abs(actual - expected) <= eps,
    `${label}: expected ${expected}, got ${actual}`
  );
}

test('annotation header height shrink (900 -> 863) maps pointer, DOM rect, thumbnail, and PNG burn-in dead-center', () => {
  // Live WebView was 1200x900 CSS px when captured; inserting .annotation-header (37px) shrinks overlay to 1200x863.
  const viewportSize = { width: 1200, height: 900 };
  const captureSize = { width: 1200, height: 900 };
  const layerSize = { width: 1200, height: 863 };

  const box = renderedImageBox(layerSize, captureSize, 'top-center');
  const expectedScale = 863 / 900;
  assertClose(box.width, 1200 * expectedScale, 'rendered width');
  assertClose(box.height, 863, 'rendered height');
  assertClose(box.offsetX, (1200 - box.width) / 2, 'centered offsetX');
  assertClose(box.offsetY, 0, 'top-aligned offsetY');

  // Click in the left pillarbox margin outside the contained image -> null.
  assert.equal(overlayPointToViewport({ x: 5, y: 100 }, box, viewportSize), null);
  // Click in the right pillarbox margin -> null.
  assert.equal(overlayPointToViewport({ x: 1195, y: 100 }, box, viewportSize), null);

  // Target button in live DOM at viewport rect (600, 450, 120, 40) (center = (660, 470)).
  const domRect = { x: 600, y: 450, width: 120, height: 40 };
  const overlayRect = viewportRectToOverlay(domRect, box, viewportSize);
  const overlayCenter = {
    x: overlayRect.x + overlayRect.width / 2,
    y: overlayRect.y + overlayRect.height / 2
  };

  // Pointing at the visual center of the button on the shrunken backdrop hits the exact DOM center.
  const mappedPoint = overlayPointToViewport(overlayCenter, box, viewportSize);
  assert.ok(mappedPoint);
  assertClose(mappedPoint.x, 660, 'round-trip center x');
  assertClose(mappedPoint.y, 470, 'round-trip center y');

  // Burning the overlay rect back into capture PNG pixels lands dead-center on (600, 450, 120, 40).
  const [scaled] = scaleShapes(
    [{ kind: 'element', ...overlayRect, tag: 'button' }],
    box,
    captureSize
  );
  assert.equal(scaled.kind, 'element');
  assertClose(scaled.x, 600, 'exported PNG rect x');
  assertClose(scaled.y, 450, 'exported PNG rect y');
  assertClose(scaled.width, 120, 'exported PNG rect width');
  assertClose(scaled.height, 40, 'exported PNG rect height');

  // Mini-composer 30x20 thumbnail crop centers exactly on the element without pillarbox drift.
  const thumb = thumbnailCropStyle(overlayRect, box, { width: 30, height: 20 });
  const thumbScale = Math.min(30 / overlayRect.width, 20 / overlayRect.height);
  assertClose(thumb.backgroundWidth, box.width * thumbScale, 'thumb bg width');
  assertClose(thumb.backgroundHeight, box.height * thumbScale, 'thumb bg height');
  // The element's top-left pixel inside the image is at fraction (600/1200, 450/900) = (0.5, 0.5).
  const elementLeftInThumb = thumb.backgroundX + 0.5 * thumb.backgroundWidth;
  const elementTopInThumb = thumb.backgroundY + 0.5 * thumb.backgroundHeight;
  assertClose(elementLeftInThumb, (30 - overlayRect.width * thumbScale) / 2, 'thumb element left');
  assertClose(elementTopInThumb, (20 - overlayRect.height * thumbScale) / 2, 'thumb element top');
});

test('HiDPI (dpr = 2) capture maps viewport CSS coordinates and 2x PNG pixels accurately', () => {
  const captureSize = { width: 2000, height: 1800 }; // 1000x900 CSS viewport at dpr=2
  const viewportSize = resolveViewportSize(null, captureSize, 2);
  assert.deepEqual(viewportSize, { width: 1000, height: 900 });

  const layerSize = { width: 1000, height: 863 };
  const box = renderedImageBox(layerSize, captureSize, 'top-center');
  assertClose(box.height, 863, 'HiDPI rendered height');
  assertClose(box.width, 1000 * (863 / 900), 'HiDPI rendered width');

  const domRect = { x: 250, y: 300, width: 100, height: 50 };
  const overlayRect = viewportRectToOverlay(domRect, box, viewportSize);

  // Round-trip overlay rect -> viewport rect recovers exact DOM rect.
  const recovered = overlayRectToViewport(overlayRect, box, viewportSize);
  assert.ok(recovered);
  assertClose(recovered.x, 250, 'HiDPI recovered x');
  assertClose(recovered.y, 300, 'HiDPI recovered y');
  assertClose(recovered.width, 100, 'HiDPI recovered width');
  assertClose(recovered.height, 50, 'HiDPI recovered height');

  // Exporting onto the 2000x1800 PNG scales to exact 2x physical pixels (500, 600, 200, 100).
  const [burned] = scaleShapes(
    [{ kind: 'region', ...overlayRect }],
    box,
    captureSize
  );
  assert.equal(burned.kind, 'region');
  assertClose(burned.x, 500, 'HiDPI PNG x');
  assertClose(burned.y, 600, 'HiDPI PNG y');
  assertClose(burned.width, 200, 'HiDPI PNG width');
  assertClose(burned.height, 100, 'HiDPI PNG height');
});

test('horizontal resize or expand mid-annotation preserves exact pin and box alignment', () => {
  const viewportSize = { width: 1000, height: 900 };
  const captureSize = { width: 1000, height: 900 };

  // Initially split view: 1000x863 overlay
  const initialBox = renderedImageBox({ width: 1000, height: 863 }, captureSize, 'top-center');
  // User expands pane mid-annotation -> 1500x863 overlay (backdrop shifts horizontally by +250px)
  const expandedBox = renderedImageBox({ width: 1500, height: 863 }, captureSize, 'top-center');
  assertClose(expandedBox.offsetX - initialBox.offsetX, 250, 'horizontal shift on expand');
  assertClose(expandedBox.width, initialBox.width, 'width preserved when height-constrained');

  // A DOM element stored in viewport space reprojects cleanly onto the expanded backdrop.
  const domPin = { x: 400, y: 200 };
  const initialPin = viewportPointToOverlay(domPin, initialBox, viewportSize);
  const expandedPin = viewportPointToOverlay(domPin, expandedBox, viewportSize);
  assertClose(expandedPin.x - initialPin.x, 250, 'pin tracks centered backdrop shift');
  assertClose(expandedPin.y, initialPin.y, 'pin y unchanged');

  // Clicking that shifted pin on the expanded overlay resolves back to the exact same viewport point.
  const repicked = overlayPointToViewport(expandedPin, expandedBox, viewportSize);
  assert.ok(repicked);
  assertClose(repicked.x, domPin.x, 'repicked x after expand');
  assertClose(repicked.y, domPin.y, 'repicked y after expand');
});

test('resolveViewportSize falls back to captureSize / dpr when host aspect ratio disagrees by >5%', () => {
  // Matching aspect ratio (within 5%): keeps exact host CSS dimensions even if capture is rounded.
  const matched = resolveViewportSize({ width: 1000, height: 800 }, { width: 2000, height: 1600 }, 2);
  assert.deepEqual(matched, { width: 1000, height: 800 });

  // Aspect mismatch >5% (e.g. mobile preset clamp or stale pre-resize measurement): falls back to capture / dpr.
  const mismatched = resolveViewportSize({ width: 1200, height: 900 }, { width: 780, height: 1688 }, 2);
  assert.deepEqual(mismatched, { width: 390, height: 844 });
});
