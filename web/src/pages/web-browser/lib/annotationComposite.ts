/**
 * annotationComposite.ts — the marks drawn on a page, and burning them in.
 *
 * The geometry here is pure — no DOM — so it can be tested under Node. Only
 * `drawShapes` and `compositeAnnotations` need a canvas.
 */
import type { BrowserMarkupCapture } from '../model/webBrowserTypes.ts';

export type AnnotationShape =
  | { kind: 'region'; x: number; y: number; width: number; height: number }
  | { kind: 'stroke'; points: readonly { x: number; y: number }[] }
  | { kind: 'element'; x: number; y: number; width: number; height: number; tag: string };

export interface PlacedAnnotationShape {
  id: string;
  shape: AnnotationShape;
}

export interface AnnotationSurfaceSize {
  width: number;
  height: number;
  offsetX?: number;
  offsetY?: number;
}

export const STROKE_HIT_TOLERANCE = 8;

const MARK_LINE = 'rgba(37, 99, 235, 0.95)';
const MARK_FILL = 'rgba(37, 99, 235, 0.14)';
const MARK_WIDTH = 2;

function box(shape: AnnotationShape): { width: number; height: number } {
  if (shape.kind === 'stroke') {
    const xs = shape.points.map((point) => point.x);
    const ys = shape.points.map((point) => point.y);
    return {
      width: Math.max(...xs) - Math.min(...xs),
      height: Math.max(...ys) - Math.min(...ys)
    };
  }
  return { width: Math.abs(shape.width), height: Math.abs(shape.height) };
}

function isDrawable(shape: AnnotationShape): boolean {
  const size = box(shape);
  if (shape.kind === 'stroke') {
    if (shape.points.length < 2) return false;
    return Math.max(size.width, size.height) >= 1;
  }
  return size.width >= 1 && size.height >= 1;
}

export function liveShapes(
  shapes: readonly PlacedAnnotationShape[],
  erased: ReadonlySet<string>
): PlacedAnnotationShape[] {
  return shapes.filter((item) => !erased.has(item.id) && isDrawable(item.shape));
}

function withinRect(
  shape: { x: number; y: number; width: number; height: number },
  x: number,
  y: number
): boolean {
  const left = Math.min(shape.x, shape.x + shape.width);
  const top = Math.min(shape.y, shape.y + shape.height);
  return (
    x >= left &&
    x <= left + Math.abs(shape.width) &&
    y >= top &&
    y <= top + Math.abs(shape.height)
  );
}

function distanceToSegment(
  px: number,
  py: number,
  ax: number,
  ay: number,
  bx: number,
  by: number
): number {
  const dx = bx - ax;
  const dy = by - ay;
  const lengthSquared = dx * dx + dy * dy;
  if (lengthSquared === 0) return Math.hypot(px - ax, py - ay);
  const along = Math.min(1, Math.max(0, ((px - ax) * dx + (py - ay) * dy) / lengthSquared));
  return Math.hypot(px - (ax + along * dx), py - (ay + along * dy));
}

function withinStroke(
  points: readonly { x: number; y: number }[],
  x: number,
  y: number
): boolean {
  for (let index = 1; index < points.length; index += 1) {
    const from = points[index - 1];
    const to = points[index];
    if (distanceToSegment(x, y, from.x, from.y, to.x, to.y) <= STROKE_HIT_TOLERANCE) return true;
  }
  return false;
}

export function shapeAtPoint(
  shapes: readonly PlacedAnnotationShape[],
  x: number,
  y: number
): string | null {
  for (let index = shapes.length - 1; index >= 0; index -= 1) {
    const { id, shape } = shapes[index];
    const hit = shape.kind === 'stroke' ? withinStroke(shape.points, x, y) : withinRect(shape, x, y);
    if (hit) return id;
  }
  return null;
}

export function scaleShapes(
  shapes: readonly AnnotationShape[],
  layer: AnnotationSurfaceSize,
  image: AnnotationSurfaceSize
): AnnotationShape[] {
  const offsetX = layer.offsetX ?? 0;
  const offsetY = layer.offsetY ?? 0;
  const scaleX = layer.width > 0 ? image.width / layer.width : 1;
  const scaleY = layer.height > 0 ? image.height / layer.height : 1;
  return shapes.map((shape) => {
    if (shape.kind === 'stroke') {
      return {
        kind: 'stroke',
        points: shape.points.map((point) => ({
          x: (point.x - offsetX) * scaleX,
          y: (point.y - offsetY) * scaleY
        }))
      };
    }
    const scaled = {
      x: (shape.x - offsetX) * scaleX,
      y: (shape.y - offsetY) * scaleY,
      width: shape.width * scaleX,
      height: shape.height * scaleY
    };
    return shape.kind === 'element' ? { kind: 'element', ...scaled, tag: shape.tag } : { kind: 'region', ...scaled };
  });
}

export function drawShapes(
  context: CanvasRenderingContext2D,
  shapes: readonly AnnotationShape[],
  scale = 1
): void {
  context.save();
  context.lineJoin = 'round';
  context.lineCap = 'round';
  context.lineWidth = MARK_WIDTH * Math.max(1, scale);
  context.strokeStyle = MARK_LINE;
  context.fillStyle = MARK_FILL;
  for (const shape of shapes) {
    if (shape.kind === 'stroke') {
      context.beginPath();
      context.moveTo(shape.points[0].x, shape.points[0].y);
      for (const point of shape.points.slice(1)) context.lineTo(point.x, point.y);
      context.stroke();
      continue;
    }
    context.beginPath();
    context.rect(shape.x, shape.y, shape.width, shape.height);
    context.fill();
    context.stroke();
  }
  context.restore();
}

export function captureFileName(url: string): string {
  let host = 'page';
  try {
    host = new URL(url).hostname || 'page';
  } catch {
    host = 'page';
  }
  return `${host.replace(/[^a-z0-9.-]+/gi, '-')}-markup.png`;
}

function blobFrom(capture: BrowserMarkupCapture): Blob {
  return new Blob([Uint8Array.from(capture.bytes)], { type: capture.mimeType || 'image/png' });
}

function fileFromCanvasPng(canvas: HTMLCanvasElement, name: string): File {
  const dataUrl = canvas.toDataURL('image/png');
  const comma = dataUrl.indexOf(',');
  if (!dataUrl.startsWith('data:image/png') || comma < 0) {
    throw new Error('The marked-up picture could not be written.');
  }

  const binary = atob(dataUrl.slice(comma + 1));
  const bytes = new Uint8Array(binary.length);
  for (let index = 0; index < binary.length; index += 1) {
    bytes[index] = binary.charCodeAt(index);
  }
  return new File([bytes], name, { type: 'image/png' });
}

export async function compositeAnnotations(
  capture: BrowserMarkupCapture,
  shapes: readonly AnnotationShape[],
  layer: AnnotationSurfaceSize,
  options: { url?: string } = {}
): Promise<File> {
  const name = captureFileName(options.url ?? '');
  const source = blobFrom(capture);
  const bitmap = await createImageBitmap(source);
  const width = capture.width || bitmap.width;
  const height = capture.height || bitmap.height;

  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  const context = canvas.getContext('2d');
  if (!context) {
    bitmap.close();
    throw new Error('This build cannot draw on a canvas, so the marks cannot be added to the picture.');
  }
  context.drawImage(bitmap, 0, 0, width, height);
  bitmap.close();

  drawShapes(context, scaleShapes(shapes, layer, { width, height }), layer.width > 0 ? width / layer.width : 1);

  return fileFromCanvasPng(canvas, name);
}
