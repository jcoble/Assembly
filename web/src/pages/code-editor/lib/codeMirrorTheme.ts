/**
 * CodeMirror 6 theme builder synced with Assembly's active theme tokens & mono font registry.
 * Ported from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/editor/codeMirrorTheme.ts`.
 */

import { HighlightStyle, syntaxHighlighting } from '@codemirror/language';
import type { Extension } from '@codemirror/state';
import { EditorView } from '@codemirror/view';
import { tags } from '@lezer/highlight';

import { currentTheme, getMonoFont } from '@/shared/theme';

const darkSyntax = HighlightStyle.define([
  { tag: [tags.keyword, tags.modifier], color: '#54b9ff' },
  { tag: [tags.name, tags.variableName], color: '#4bf3c8' },
  { tag: [tags.definition(tags.name), tags.function(tags.variableName)], color: '#00daef' },
  { tag: [tags.typeName, tags.className, tags.namespace], color: '#acafff' },
  { tag: [tags.string, tags.regexp], color: '#ffd493' },
  { tag: tags.number, color: '#ffd493' },
  { tag: [tags.bool, tags.null], color: '#54b9ff' },
  { tag: [tags.comment, tags.meta], color: '#8f9199', fontStyle: 'italic' },
  { tag: [tags.operator, tags.punctuation], color: '#eef0f9' },
  { tag: [tags.propertyName, tags.attributeName], color: '#4bf3c8' },
  { tag: tags.invalid, color: '#f06788', textDecoration: 'underline' }
]);

const lightSyntax = HighlightStyle.define([
  { tag: [tags.keyword, tags.modifier], color: '#0969da' },
  { tag: [tags.name, tags.variableName], color: '#1f2328' },
  { tag: [tags.definition(tags.name), tags.function(tags.variableName)], color: '#8250df' },
  { tag: [tags.typeName, tags.className, tags.namespace], color: '#953800' },
  { tag: [tags.string, tags.regexp], color: '#0a3069' },
  { tag: tags.number, color: '#0550ae' },
  { tag: [tags.bool, tags.null], color: '#0550ae' },
  { tag: [tags.comment, tags.meta], color: '#6e7781', fontStyle: 'italic' },
  { tag: [tags.operator, tags.punctuation], color: '#24292f' },
  { tag: [tags.propertyName, tags.attributeName], color: '#116329' },
  { tag: tags.invalid, color: '#cf222e', textDecoration: 'underline' }
]);

export interface CodeMirrorAppearance {
  fontFamily: string;
  fontSize: number;
  lineHeight: number;
  fontLigatures: boolean;
}

const defaultAppearance: CodeMirrorAppearance = {
  fontFamily: 'system',
  fontSize: 13,
  lineHeight: 21,
  fontLigatures: false
};

const themesByAppearance = new Map<string, Extension>();

export function codeMirrorThemeForAppearance(
  appearance: CodeMirrorAppearance = defaultAppearance,
  dark = true
): Extension {
  const key = `${dark ? 'dark' : 'light'}|${appearance.fontFamily}|${appearance.fontSize}|${appearance.lineHeight}|${appearance.fontLigatures}`;
  const cached = themesByAppearance.get(key);
  if (cached) return cached;

  const editorFontFamily = getMonoFont(appearance.fontFamily).stack;
  const theme = [
    EditorView.theme(
      {
        '&': {
          height: '100%',
          backgroundColor: 'var(--color-surface-solid, var(--card))',
          color: 'var(--color-text, var(--foreground))',
          fontSize: `${appearance.fontSize}px`
        },
        '.cm-scroller': {
          overflow: 'auto',
          fontFamily: editorFontFamily,
          fontVariantLigatures: appearance.fontLigatures ? 'normal' : 'none',
          lineHeight: `${appearance.lineHeight}px`
        },
        '.cm-content': { caretColor: 'var(--color-accent, #82aaff)' },
        '.cm-cursor, .cm-dropCursor': {
          borderLeftColor: 'var(--color-accent, #82aaff)'
        },
        '.cm-selectionBackground, ::selection': {
          backgroundColor: 'var(--color-text-selection) !important'
        },
        '.cm-activeLine': {
          backgroundColor: 'color-mix(in srgb, var(--color-text) 5%, transparent)'
        },
        '.cm-gutters': {
          backgroundColor: 'var(--color-surface-solid, var(--card))',
          color: 'var(--color-text-3, #545864)',
          borderRight: 'none'
        },
        '.cm-activeLineGutter': {
          backgroundColor: 'color-mix(in srgb, var(--color-text) 8%, transparent)',
          color: 'var(--color-text-2, #858b98)'
        },
        '.cm-tooltip': {
          backgroundColor: 'var(--color-elevated, #20242c)',
          color: 'var(--color-text, #d8dee9)',
          border: '1px solid var(--color-border, #303641)'
        },
        '.cm-tooltip-autocomplete > ul > li[aria-selected]': {
          backgroundColor: 'color-mix(in srgb, var(--color-accent, #82aaff) 22%, transparent)',
          color: 'var(--color-text, #d8dee9)'
        },
        '.cm-panels': {
          backgroundColor: 'var(--color-elevated, #20242c)',
          color: 'var(--color-text, #d8dee9)'
        }
      },
      { dark }
    ),
    syntaxHighlighting(dark ? darkSyntax : lightSyntax)
  ];
  themesByAppearance.set(key, theme);
  return theme;
}

export async function loadCodeMirrorTheme(
  _themeId: unknown,
  appearance: CodeMirrorAppearance = defaultAppearance
): Promise<Extension> {
  const isLight = currentTheme().monaco.base === 'vs';
  return codeMirrorThemeForAppearance(appearance, !isLight);
}
