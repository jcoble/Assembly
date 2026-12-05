#!/usr/bin/env node
// Diff-scoped UI terminology linter: flags newly added/modified user-facing UI string literals and
// Svelte template text that use "thread"/"threads" for Assembly sessions.
// Excludes PR review thread folders (pull_requests/ and pull-requests/), test files, comments, and identifiers.
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

export interface TerminologyHit {
  file: string;
  line: number;
  snippet: string;
}

const OS_THREAD_RE = /\b(?:main|background|worker|ui|render|io|os|blocking|dedicated|spawned)\s+threads?\b/gi;
const DISALLOWED_THREAD_RE = /(?<![A-Za-z0-9_./:-])\bthreads?\b(?![A-Za-z0-9_/-]|\.[A-Za-z0-9_])/i;

const NON_COPY_ATTRS = new Set([
  'class', 'id', 'for', 'name', 'href', 'src', 'slot', 'role', 'type', 'style',
  'viewbox', 'd', 'fill', 'stroke', 'xmlns', 'rel', 'target', 'method', 'action',
  'autocomplete', 'inputmode', 'pattern', 'accept', 'key', 'part', 'exportparts',
  'is', 'lang', 'dir', 'tabindex', 'width', 'height',
  'aria-controls', 'aria-labelledby', 'aria-describedby', 'aria-owns'
]);
const NON_COPY_PREFIXES = ['data-', 'on:', 'bind:', 'use:', 'class:', 'style:', 'in:', 'out:', 'transition:', 'animate:'];
const REGEX_KEYWORDS = new Set(['return', 'throw', 'case', 'in', 'of', 'typeof', 'void', 'delete', 'new', 'await', 'yield']);

export function isScannedUiFile(filePath: string): boolean {
  const norm = filePath.replace(/\\/g, '/').replace(/^\.\//, '');
  if (/(?:^|\/)pull[-_]requests(?:\/|$)/i.test(norm)) return false;
  if (
    /(?:^|\/)(?:__tests__|tests|[A-Za-z0-9_-]+_tests)(?:\/|$)/i.test(norm) ||
    /\.(?:test|spec)\.(?:ts|svelte)$/i.test(norm) ||
    /(?:_tests?\.rs|\/tests\.rs|^tests\.rs)$/i.test(norm) ||
    norm.endsWith('.d.ts')
  ) {
    return false;
  }
  return (
    (norm.startsWith('web/src/') && (norm.endsWith('.svelte') || norm.endsWith('.ts'))) ||
    ((norm.startsWith('desktop/src/features/') || norm.startsWith('desktop/src/components/')) && norm.endsWith('.rs'))
  );
}

export function containsDisallowedThreadCopy(text: string): boolean {
  if (!/thread/i.test(text)) return false;
  return DISALLOWED_THREAD_RE.test(text.replace(OS_THREAD_RE, ''));
}

export function parseAddedLinesFromDiff(diffText: string): Map<string, Set<number>> {
  const map = new Map<string, Set<number>>();
  let file = '';
  let line = 0;
  for (const raw of diffText.split('\n')) {
    if (raw.startsWith('+++ ')) {
      const target = raw.slice(4).trim();
      file = target.startsWith('b/') ? target.slice(2) : target === '/dev/null' ? '' : target;
      continue;
    }
    const hunk = /^@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@/.exec(raw);
    if (hunk) { line = Number(hunk[1]); continue; }
    if (!file) continue;
    if (raw.startsWith('+') && !raw.startsWith('+++')) {
      let set = map.get(file);
      if (!set) { set = new Set<number>(); map.set(file, set); }
      set.add(line++);
    } else if (raw.startsWith(' ')) {
      line++;
    }
  }
  return map;
}

const countNewlines = (text: string) => {
  let n = 0;
  for (let i = 0; i < text.length; i++) if (text[i] === '\n') n++;
  return n;
};

interface ScanCtx {
  file: string;
  onlyLines?: Set<number>;
  hits: TerminologyHit[];
  seenLines: Set<number>;
}

function recordLines(ctx: ScanCtx, text: string, startLine: number): void {
  const parts = text.split('\n');
  for (let off = 0; off < parts.length; off++) {
    const ln = startLine + off;
    if ((ctx.onlyLines && !ctx.onlyLines.has(ln)) || ctx.seenLines.has(ln)) continue;
    const part = parts[off].trim();
    if (containsDisallowedThreadCopy(part)) {
      ctx.seenLines.add(ln);
      ctx.hits.push({ file: ctx.file, line: ln, snippet: part.slice(0, 140) });
    }
  }
}

function readBalancedBraces(src: string, openIdx: number): { content: string; endIdx: number; newlines: number } {
  let depth = 1, i = openIdx + 1, newlines = 0, quote = '';
  while (i < src.length && depth > 0) {
    const ch = src[i];
    if (ch === '\n') newlines++;
    if (quote) {
      if (ch === '\\') { if (src[i + 1] === '\n') newlines++; i += 2; continue; }
      if (ch === quote) quote = '';
      i++;
      continue;
    }
    if (ch === '/' && src[i + 1] === '/') { while (i < src.length && src[i] !== '\n') i++; continue; }
    if (ch === '/' && src[i + 1] === '*') {
      i += 2;
      while (i < src.length && !(src[i] === '*' && src[i + 1] === '/')) { if (src[i] === '\n') newlines++; i++; }
      i += 2;
      continue;
    }
    if (ch === "'" || ch === '"' || ch === '`') { quote = ch; i++; continue; }
    if (ch === '{') depth++;
    else if (ch === '}') depth--;
    i++;
  }
  return { content: src.slice(openIdx + 1, i - 1), endIdx: i, newlines };
}

function scanTsCode(ctx: ScanCtx, code: string, startLine: number): void {
  let line = startLine, prevNonWs = '', prevWord = '', curWord = '', braceDepth = 0;
  const tplDepths: number[] = [];
  const flushWord = () => { if (curWord) { prevWord = curWord; curWord = ''; } };

  const scanTemplate = (i: number): number => {
    const start = line;
    let buf = '';
    while (i < code.length) {
      const ch = code[i];
      if (ch === '\\') { if (code[i + 1] === '\n') line++; buf += ch + (code[i + 1] ?? ''); i += 2; continue; }
      if (ch === '`') { recordLines(ctx, buf, start); prevNonWs = '`'; prevWord = ''; return i + 1; }
      if (ch === '$' && code[i + 1] === '{') {
        recordLines(ctx, buf, start);
        tplDepths.push(braceDepth++);
        prevNonWs = '{'; prevWord = '';
        return i + 2;
      }
      if (ch === '\n') line++;
      buf += ch; i++;
    }
    recordLines(ctx, buf, start);
    return i;
  };

  for (let i = 0; i < code.length; ) {
    const ch = code[i];
    if (ch === '\n') { flushWord(); line++; i++; continue; }
    if (/\s/.test(ch)) { flushWord(); i++; continue; }
    if (ch === '/' && code[i + 1] === '/') { flushWord(); i += 2; while (i < code.length && code[i] !== '\n') i++; continue; }
    if (ch === '/' && code[i + 1] === '*') {
      flushWord(); i += 2;
      while (i < code.length && !(code[i] === '*' && code[i + 1] === '/')) { if (code[i] === '\n') line++; i++; }
      i += 2; continue;
    }
    if (ch === '/' && (!prevNonWs || '(=,:![&|?;{}+-*~^%<>'.includes(prevNonWs) || REGEX_KEYWORDS.has(prevWord))) {
      flushWord(); i++;
      let inClass = false;
      while (i < code.length && code[i] !== '\n') {
        if (code[i] === '\\') { i += 2; continue; }
        if (code[i] === '[') inClass = true;
        else if (code[i] === ']') inClass = false;
        else if (code[i] === '/' && !inClass) { i++; break; }
        i++;
      }
      while (i < code.length && /[a-z]/i.test(code[i])) i++;
      prevNonWs = '/'; prevWord = ''; continue;
    }
    if (ch === "'" || ch === '"') {
      flushWord();
      const skipImport = prevWord === 'from' || prevWord === 'import';
      const quote = ch, strLine = line;
      let buf = '';
      i++;
      while (i < code.length && code[i] !== quote) {
        if (code[i] === '\\') { if (code[i + 1] === '\n') line++; buf += code[i + 1] ?? ''; i += 2; continue; }
        if (code[i] === '\n') line++;
        buf += code[i++];
      }
      i++;
      if (!skipImport) recordLines(ctx, buf, strLine);
      prevNonWs = quote; prevWord = ''; continue;
    }
    if (ch === '`') { flushWord(); i = scanTemplate(i + 1); continue; }
    if (ch === '{') { flushWord(); braceDepth++; prevNonWs = '{'; prevWord = ''; i++; continue; }
    if (ch === '}') {
      flushWord();
      braceDepth = Math.max(0, braceDepth - 1);
      if (tplDepths.length > 0 && tplDepths[tplDepths.length - 1] === braceDepth) {
        tplDepths.pop(); i = scanTemplate(i + 1); continue;
      }
      prevNonWs = '}'; prevWord = ''; i++; continue;
    }
    if (/[A-Za-z0-9_$]/.test(ch)) { curWord += ch; prevNonWs = ch; i++; continue; }
    flushWord(); prevNonWs = ch; prevWord = ''; i++;
  }
}

function isNonCopyAttr(name: string): boolean {
  const lower = name.toLowerCase();
  return NON_COPY_ATTRS.has(lower) || NON_COPY_PREFIXES.some((p) => lower.startsWith(p));
}

function scanSvelte(ctx: ScanCtx, src: string): void {
  let line = 1, i = 0, textLine = 1, textBuf = '';
  const flushText = () => { if (textBuf) { recordLines(ctx, textBuf, textLine); textBuf = ''; } };

  while (i < src.length) {
    if (src.startsWith('<!--', i)) {
      flushText();
      const end = src.indexOf('-->', i + 4);
      const stop = end < 0 ? src.length : end + 3;
      line += countNewlines(src.slice(i, stop));
      i = stop; continue;
    }
    const block = /^<(script|style)\b[^>]*>/i.exec(src.slice(i));
    if (block) {
      flushText();
      line += countNewlines(block[0]);
      const bodyStart = i + block[0].length;
      const rest = src.slice(bodyStart);
      const close = new RegExp(`</${block[1]}\\s*>`, 'i').exec(rest);
      const body = close ? rest.slice(0, close.index) : rest;
      if (block[1].toLowerCase() === 'script') scanTsCode(ctx, body, line);
      line += countNewlines(body) + (close ? countNewlines(close[0]) : 0);
      i = close ? bodyStart + close.index + close[0].length : src.length;
      continue;
    }
    if (src[i] === '<' && /[A-Za-z/!]/.test(src[i + 1] ?? '')) {
      flushText(); i++;
      while (i < src.length && !/[\s/>]/.test(src[i])) i++;
      while (i < src.length && src[i] !== '>') {
        if (src[i] === '\n') { line++; i++; continue; }
        if (/\s/.test(src[i]) || src[i] === '/') { i++; continue; }
        if (src[i] === '{') {
          const b = readBalancedBraces(src, i);
          scanTsCode(ctx, b.content, line);
          line += b.newlines; i = b.endIdx; continue;
        }
        const aStart = i;
        while (i < src.length && !/[\s=/>]/.test(src[i])) i++;
        const attrName = src.slice(aStart, i);
        while (i < src.length && /[ \t\r\n]/.test(src[i])) { if (src[i] === '\n') line++; i++; }
        if (src[i] !== '=') continue;
        i++;
        while (i < src.length && /[ \t\r\n]/.test(src[i])) { if (src[i] === '\n') line++; i++; }
        const skip = isNonCopyAttr(attrName);
        if (src[i] === '"' || src[i] === "'") {
          const q = src[i++], vLine = line;
          let val = '';
          while (i < src.length && src[i] !== q) { if (src[i] === '\n') line++; val += src[i++]; }
          if (src[i] === q) i++;
          if (!skip) recordLines(ctx, val, vLine);
        } else if (src[i] === '{') {
          const b = readBalancedBraces(src, i);
          if (!skip) scanTsCode(ctx, b.content, line);
          line += b.newlines; i = b.endIdx;
        }
      }
      if (src[i] === '>') i++;
      continue;
    }
    if (src[i] === '{') {
      flushText();
      const b = readBalancedBraces(src, i);
      scanTsCode(ctx, b.content, line);
      line += b.newlines; i = b.endIdx; continue;
    }
    if (!textBuf) textLine = line;
    if (src[i] === '\n') line++;
    textBuf += src[i++];
  }
  flushText();
}

function scanRust(ctx: ScanCtx, src: string): void {
  let line = 1, i = 0;
  while (i < src.length) {
    const ch = src[i];
    if (ch === '\n') { line++; i++; continue; }
    if (ch === '/' && src[i + 1] === '/') { while (i < src.length && src[i] !== '\n') i++; continue; }
    if (ch === '/' && src[i + 1] === '*') {
      let depth = 1; i += 2;
      while (i < src.length && depth > 0) {
        if (src[i] === '/' && src[i + 1] === '*') { depth++; i += 2; }
        else if (src[i] === '*' && src[i + 1] === '/') { depth--; i += 2; }
        else { if (src[i] === '\n') line++; i++; }
      }
      continue;
    }
    if (ch === '#' && (src[i + 1] === '[' || (src[i + 1] === '!' && src[i + 2] === '['))) {
      const start = i;
      i += src[i + 1] === '!' ? 3 : 2;
      let depth = 1;
      while (i < src.length && depth > 0) {
        if (src[i] === '\n') line++;
        else if (src[i] === '[') depth++;
        else if (src[i] === ']') depth--;
        i++;
      }
      if (/#\[\s*cfg\s*\(\s*test\s*\)\s*\]/.test(src.slice(start, i))) {
        let j = i, extra = 0;
        while (j < src.length && src[j] !== '{' && src[j] !== ';') { if (src[j] === '\n') extra++; j++; }
        if (src[j] === '{') { const b = readBalancedBraces(src, j); line += extra + b.newlines; i = b.endIdx; }
      }
      continue;
    }
    const raw = /^(b?)r(#*)"/.exec(src.slice(i));
    if (raw && (i === 0 || !/[A-Za-z0-9_]/.test(src[i - 1]))) {
      const strLine = line, close = '"' + raw[2];
      i += raw[0].length;
      const end = src.indexOf(close, i);
      const body = end < 0 ? src.slice(i) : src.slice(i, end);
      line += countNewlines(body);
      i = end < 0 ? src.length : end + close.length;
      if (raw[1] !== 'b') recordLines(ctx, body, strLine);
      continue;
    }
    if (ch === '"') {
      const isByte = i > 0 && src[i - 1] === 'b' && (i === 1 || !/[A-Za-z0-9_]/.test(src[i - 2]));
      const strLine = line;
      let buf = '';
      i++;
      while (i < src.length && src[i] !== '"') {
        if (src[i] === '\\') { if (src[i + 1] === '\n') line++; buf += src[i + 1] ?? ''; i += 2; continue; }
        if (src[i] === '\n') line++;
        buf += src[i++];
      }
      if (src[i] === '"') i++;
      if (!isByte) recordLines(ctx, buf, strLine);
      continue;
    }
    i++;
  }
}

export function scanSourceText(filePath: string, content: string, onlyLines?: Set<number>): TerminologyHit[] {
  if (!isScannedUiFile(filePath)) return [];
  const norm = filePath.replace(/\\/g, '/');
  const ctx: ScanCtx = { file: norm, onlyLines, hits: [], seenLines: new Set<number>() };
  if (norm.endsWith('.svelte')) scanSvelte(ctx, content);
  else if (norm.endsWith('.ts')) scanTsCode(ctx, content, 1);
  else if (norm.endsWith('.rs')) scanRust(ctx, content);
  return ctx.hits;
}

export interface RunLintOptions {
  cwd?: string;
  env?: NodeJS.ProcessEnv;
}

export function runTerminologyLint(options: RunLintOptions = {}): {
  status: number;
  skipped: boolean;
  hits: TerminologyHit[];
  error?: string;
} {
  const cwd = options.cwd ?? process.cwd();
  const env = options.env ?? process.env;
  const stagedOnly = Boolean(env.LINT_STAGED_ONLY);
  const lintBase = (env.LINT_BASE ?? '').trim();
  if (!stagedOnly && !lintBase) return { status: 0, skipped: true, hits: [] };

  const scope = ['web/src', 'desktop/src/features', 'desktop/src/components'];
  const diffArgs = stagedOnly
    ? ['-c', 'core.quotePath=false', 'diff', '--cached', '-U0', '--diff-filter=ACMR', '--', ...scope]
    : ['-c', 'core.quotePath=false', 'diff', '-U0', '--diff-filter=ACMR', lintBase, 'HEAD', '--', ...scope];

  let diffText = '';
  try {
    diffText = execFileSync('git', diffArgs, {
      cwd, encoding: 'utf8', maxBuffer: 16 * 1024 * 1024, stdio: ['ignore', 'pipe', 'pipe']
    });
  } catch (error) {
    return { status: 2, skipped: false, hits: [], error: `ui terminology: git diff failed: ${String(error)}` };
  }

  const hits: TerminologyHit[] = [];
  for (const [file, lines] of parseAddedLinesFromDiff(diffText).entries()) {
    if (!isScannedUiFile(file)) continue;
    let content = '';
    try {
      const ref = stagedOnly ? `:${file}` : `HEAD:${file}`;
      content = execFileSync('git', ['show', ref], {
        cwd, encoding: 'utf8', maxBuffer: 16 * 1024 * 1024, stdio: ['ignore', 'pipe', 'ignore']
      });
    } catch {
      const diskPath = resolve(cwd, file);
      if (!existsSync(diskPath)) continue;
      content = readFileSync(diskPath, 'utf8');
    }
    hits.push(...scanSourceText(file, content, lines));
  }
  return { status: hits.length > 0 ? 1 : 0, skipped: false, hits };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const result = runTerminologyLint();
  if (result.error) { process.stderr.write(result.error + '\n'); process.exit(result.status); }
  if (result.skipped) { process.stdout.write('ui terminology: skipped (no LINT_BASE or LINT_STAGED_ONLY)\n'); process.exit(0); }
  if (result.hits.length === 0) { process.stdout.write('ui terminology: no disallowed "thread" UI copy in changed lines\n'); process.exit(0); }
  for (const hit of result.hits) {
    process.stderr.write(`ui terminology: ${hit.file}:${hit.line} uses "thread" in user-facing UI copy (use "session" instead): ${hit.snippet}\n`);
  }
  process.exit(1);
}
