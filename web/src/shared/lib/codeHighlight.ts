export {
  hasGrammar,
  highlightSource,
  plainHighlightedLines,
  type CodeTokenClass,
  type HighlightedLine,
  type HighlightedSpan
} from './syntaxTokens';

import { hasGrammar, highlightSource, plainHighlightedLines } from './syntaxTokens';
import type { HighlightedLine } from './syntaxTokens';

const MAX_HIGHLIGHT_CHARS = 40_000;
const HIGHLIGHT_CACHE_SIZE = 300;
const HIGHLIGHT_CACHE_CHARS = 100_000;
const highlighted = new Map<string, HighlightedLine[]>();
let highlightedChars = 0;

const FENCE_LANGUAGES: Record<string, string> = {
  bash: 'shell',
  c: 'cpp',
  'c++': 'cpp',
  cpp: 'cpp',
  cs: 'csharp',
  csharp: 'csharp',
  css: 'css',
  diff: 'plaintext',
  dockerfile: 'dockerfile',
  go: 'go',
  golang: 'go',
  html: 'html',
  ini: 'ini',
  java: 'java',
  javascript: 'javascript',
  js: 'javascript',
  json: 'json',
  jsonc: 'json',
  jsx: 'javascript',
  kotlin: 'kotlin',
  less: 'less',
  markdown: 'markdown',
  md: 'markdown',
  mjs: 'javascript',
  php: 'php',
  powershell: 'powershell',
  ps1: 'powershell',
  py: 'python',
  python: 'python',
  rb: 'ruby',
  ruby: 'ruby',
  rs: 'rust',
  rust: 'rust',
  scss: 'scss',
  sh: 'shell',
  shell: 'shell',
  sql: 'sql',
  svelte: 'html',
  swift: 'swift',
  toml: 'ini',
  ts: 'typescript',
  tsx: 'typescript',
  typescript: 'typescript',
  xml: 'xml',
  yaml: 'yaml',
  yml: 'yaml',
  zsh: 'shell'
};

export function languageForPath(path: string | null | undefined): string {
  const name = (path ?? '').split('/').pop() ?? '';
  const dot = name.lastIndexOf('.');
  if (dot <= 0) return name.toLowerCase() === 'dockerfile' ? 'dockerfile' : 'plaintext';
  return FENCE_LANGUAGES[name.slice(dot + 1).toLowerCase()] ?? 'plaintext';
}

export function fenceLanguage(info: string): string {
  const first = info.trim().split(/\s+/)[0]?.toLowerCase() ?? '';
  if (!first) return 'plaintext';
  return FENCE_LANGUAGES[first] ?? 'plaintext';
}

export function highlightCode(value: string, language: string): HighlightedLine[] {
  if (!hasGrammar(language) || value.length > MAX_HIGHLIGHT_CHARS) {
    return plainHighlightedLines(value);
  }
  const key = `${language}\n${value}`;
  const cached = highlighted.get(key);
  if (cached) return cached;
  const lines = highlightSource(value, language);
  highlighted.set(key, lines);
  highlightedChars += value.length;
  for (const [oldest] of highlighted) {
    if (highlighted.size <= HIGHLIGHT_CACHE_SIZE && highlightedChars <= HIGHLIGHT_CACHE_CHARS) break;
    highlighted.delete(oldest);
    highlightedChars -= oldest.length - oldest.indexOf('\n') - 1;
  }
  return lines;
}

export function cachedHighlight(value: string, language: string): HighlightedLine[] | undefined {
  return highlighted.get(`${language}\n${value}`);
}
