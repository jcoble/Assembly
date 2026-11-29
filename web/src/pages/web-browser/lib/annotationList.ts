/**
 * annotationList.ts — the numbered things the reader pointed at.
 *
 * PURE: no DOM, no canvas, no Svelte.
 */
import type { AnnotationShape, PlacedAnnotationShape } from './annotationComposite.ts';

export type AnnotationBox = Extract<AnnotationShape, { kind: 'region' } | { kind: 'element' }>;

export interface BrowserAnnotation {
  id: string;
  box: AnnotationBox;
  pin: { x: number; y: number };
  label: string;
  tag: string;
  selector: string | null;
  role: string | null;
  accessibleName: string | null;
  textSnippet: string | null;
  classes: string[];
}

export function annotationKind(item: Pick<BrowserAnnotation, 'role' | 'tag'>): string {
  const role = typeof item.role === 'string' ? item.role.trim() : '';
  return role || item.tag || 'region';
}

export interface NumberedAnnotation extends BrowserAnnotation {
  number: number;
}

export function addAnnotation(
  list: readonly BrowserAnnotation[],
  entry: BrowserAnnotation
): BrowserAnnotation[] {
  return [...list, entry];
}

export function removeAnnotation(
  list: readonly BrowserAnnotation[],
  id: string
): BrowserAnnotation[] {
  return list.filter((item) => item.id !== id);
}

export function labelAnnotation(
  list: readonly BrowserAnnotation[],
  id: string,
  label: string
): BrowserAnnotation[] {
  return list.map((item) => (item.id === id ? { ...item, label } : item));
}

export function numberAnnotations(
  list: readonly BrowserAnnotation[]
): NumberedAnnotation[] {
  return list.map((item, index) => ({ ...item, number: index + 1 }));
}

export function composeMarks(
  list: readonly BrowserAnnotation[],
  freehand: readonly PlacedAnnotationShape[]
): PlacedAnnotationShape[] {
  return [
    ...list.map((item) => ({ id: item.id, shape: item.box as AnnotationShape })),
    ...freehand
  ];
}

export function annotationCountLabel(count: number): string {
  return count === 1 ? '1 annotation' : `${count} annotations`;
}
