/**
 * annotationGeometry.ts — pure coordinate transforms between the live browser
 * viewport (CSS px), the captured PNG image pixels, and the scaled annotation
 * overlay (`object-fit: contain`, `object-position: top center`).
 *
 * PURE: no DOM, no Svelte, no side effects.
 */

export interface Size2D {
  width: number;
  height: number;
}

export interface Point2D {
  x: number;
  y: number;
}

export interface Rect2D {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface RenderedImageBox {
  offsetX: number;
  offsetY: number;
  width: number;
  height: number;
}

export type ImageAlign = 'top-center' | 'top-left' | 'center';

function validSize(size: Size2D | null | undefined): size is Size2D {
  return Boolean(
    size &&
      Number.isFinite(size.width) &&
      Number.isFinite(size.height) &&
      size.width > 0 &&
      size.height > 0
  );
}

const ASPECT_MISMATCH_TOLERANCE = 0.05;

/**
 * Resolves the pre-annotation live WebView CSS viewport dimensions.
 * Falls back to `captureSize / dpr` when the live host size is unavailable or when
 * its aspect ratio disagrees with `captureSize` by more than 5% (e.g. preset clamp or resize race).
 */
export function resolveViewportSize(
  hostSize: Size2D | null | undefined,
  captureSize: Size2D,
  devicePixelRatio = 1
): Size2D {
  if (validSize(hostSize)) {
    if (!validSize(captureSize)) {
      return { width: hostSize.width, height: hostSize.height };
    }
    const hostAspect = hostSize.width / hostSize.height;
    const captureAspect = captureSize.width / captureSize.height;
    const divergence = Math.abs(hostAspect - captureAspect) / Math.max(hostAspect, captureAspect);
    if (divergence <= ASPECT_MISMATCH_TOLERANCE) {
      return { width: hostSize.width, height: hostSize.height };
    }
  }
  const dpr = Number.isFinite(devicePixelRatio) && devicePixelRatio > 0 ? devicePixelRatio : 1;
  return {
    width: captureSize.width > 0 ? captureSize.width / dpr : 0,
    height: captureSize.height > 0 ? captureSize.height / dpr : 0
  };
}

/**
 * Computes the exact box in overlay CSS pixels occupied by an `<img class="backdrop">`
 * rendered with `object-fit: contain` inside `layerSize`.
 */
export function renderedImageBox(
  layerSize: Size2D,
  captureSize: Size2D,
  align: ImageAlign = 'top-center'
): RenderedImageBox {
  if (!validSize(layerSize)) {
    return { offsetX: 0, offsetY: 0, width: 0, height: 0 };
  }
  if (!validSize(captureSize)) {
    return { offsetX: 0, offsetY: 0, width: layerSize.width, height: layerSize.height };
  }

  const scale = Math.min(
    layerSize.width / captureSize.width,
    layerSize.height / captureSize.height
  );
  const width = captureSize.width * scale;
  const height = captureSize.height * scale;
  const offsetX = align === 'top-left' ? 0 : (layerSize.width - width) / 2;
  const offsetY = align === 'center' ? (layerSize.height - height) / 2 : 0;

  return { offsetX, offsetY, width, height };
}

/**
 * Maps a pointer coordinate in overlay CSS pixels into live viewport CSS pixels
 * for `inspect_browser_rect`. Returns `null` when the point lies outside `renderedBox`.
 */
export function overlayPointToViewport(
  point: Point2D,
  renderedBox: RenderedImageBox,
  viewportSize: Size2D
): Point2D | null {
  if (!validSize(renderedBox) || !validSize(viewportSize)) return null;
  const localX = point.x - renderedBox.offsetX;
  const localY = point.y - renderedBox.offsetY;
  if (localX < 0 || localY < 0 || localX > renderedBox.width || localY > renderedBox.height) {
    return null;
  }
  return {
    x: (localX / renderedBox.width) * viewportSize.width,
    y: (localY / renderedBox.height) * viewportSize.height
  };
}

/**
 * Maps a point in overlay CSS pixels into live viewport CSS pixels without rejecting
 * points outside `renderedBox` (used for freehand ink strokes near image edges).
 */
export function overlayPointToViewportUnclamped(
  point: Point2D,
  renderedBox: RenderedImageBox,
  viewportSize: Size2D
): Point2D {
  if (!validSize(renderedBox) || !validSize(viewportSize)) {
    return { x: point.x, y: point.y };
  }
  return {
    x: ((point.x - renderedBox.offsetX) / renderedBox.width) * viewportSize.width,
    y: ((point.y - renderedBox.offsetY) / renderedBox.height) * viewportSize.height
  };
}

/**
 * Maps a point in live viewport CSS pixels into overlay CSS pixels.
 */
export function viewportPointToOverlay(
  point: Point2D,
  renderedBox: RenderedImageBox,
  viewportSize: Size2D
): Point2D {
  if (!validSize(renderedBox) || !validSize(viewportSize)) {
    return { x: point.x, y: point.y };
  }
  return {
    x: renderedBox.offsetX + (point.x / viewportSize.width) * renderedBox.width,
    y: renderedBox.offsetY + (point.y / viewportSize.height) * renderedBox.height
  };
}

/**
 * Maps a dragged overlay rectangle into live viewport CSS pixels, intersecting with
 * `renderedBox`. Returns `null` if the intersection is smaller than 1px in either axis.
 */
export function overlayRectToViewport(
  rect: Rect2D,
  renderedBox: RenderedImageBox,
  viewportSize: Size2D
): Rect2D | null {
  if (!validSize(renderedBox) || !validSize(viewportSize)) return null;
  const x1 = Math.min(rect.x, rect.x + rect.width);
  const y1 = Math.min(rect.y, rect.y + rect.height);
  const x2 = Math.max(rect.x, rect.x + rect.width);
  const y2 = Math.max(rect.y, rect.y + rect.height);

  const left = Math.max(renderedBox.offsetX, Math.min(renderedBox.offsetX + renderedBox.width, x1));
  const top = Math.max(renderedBox.offsetY, Math.min(renderedBox.offsetY + renderedBox.height, y1));
  const right = Math.max(
    renderedBox.offsetX,
    Math.min(renderedBox.offsetX + renderedBox.width, x2)
  );
  const bottom = Math.max(
    renderedBox.offsetY,
    Math.min(renderedBox.offsetY + renderedBox.height, y2)
  );

  const width = right - left;
  const height = bottom - top;
  if (width < 1 || height < 1) return null;

  const scaleX = viewportSize.width / renderedBox.width;
  const scaleY = viewportSize.height / renderedBox.height;
  return {
    x: (left - renderedBox.offsetX) * scaleX,
    y: (top - renderedBox.offsetY) * scaleY,
    width: width * scaleX,
    height: height * scaleY
  };
}

/**
 * Maps a DOM bounding rectangle returned by `inspect_browser_rect` (viewport CSS px)
 * into overlay CSS pixels over the rendered backdrop image.
 */
export function viewportRectToOverlay(
  rect: Rect2D,
  renderedBox: RenderedImageBox,
  viewportSize: Size2D
): Rect2D {
  if (!validSize(renderedBox) || !validSize(viewportSize)) {
    return { x: rect.x, y: rect.y, width: rect.width, height: rect.height };
  }
  const scaleX = renderedBox.width / viewportSize.width;
  const scaleY = renderedBox.height / viewportSize.height;
  return {
    x: renderedBox.offsetX + rect.x * scaleX,
    y: renderedBox.offsetY + rect.y * scaleY,
    width: rect.width * scaleX,
    height: rect.height * scaleY
  };
}

export interface ThumbnailCropGeometry {
  backgroundWidth: number;
  backgroundHeight: number;
  backgroundX: number;
  backgroundY: number;
}

/**
 * Projects an overlay-space annotation box into CSS `background-size` and
 * `background-position` coordinates for a cropped mini-composer thumbnail.
 */
export function thumbnailCropStyle(
  box: Rect2D,
  renderedBox: RenderedImageBox,
  thumbSize: Size2D
): ThumbnailCropGeometry {
  const boxWidth = Math.max(1, Math.abs(box.width));
  const boxHeight = Math.max(1, Math.abs(box.height));
  const scale = Math.min(thumbSize.width / boxWidth, thumbSize.height / boxHeight);
  const relX = Math.min(box.x, box.x + box.width) - renderedBox.offsetX;
  const relY = Math.min(box.y, box.y + box.height) - renderedBox.offsetY;
  const padX = (thumbSize.width - boxWidth * scale) / 2;
  const padY = (thumbSize.height - boxHeight * scale) / 2;
  return {
    backgroundWidth: renderedBox.width * scale,
    backgroundHeight: renderedBox.height * scale,
    backgroundX: padX - relX * scale,
    backgroundY: padY - relY * scale
  };
}
