/**
 * Markdown & HTML preview view rules, frontmatter parsing, task checkbox toggling,
 * GFM block parser (headings, tables, GitHub alerts, task lists, code blocks, images, links),
 * and raster image MIME detection.
 * Ported from `mac-command-bar/tauri-svelte-preview/src/lib/shell/files/components/editor/markdownPreview.ts`.
 */

import {
  encodeRemoteWorkspacePath,
  fenceLanguage,
  parseRemoteWorkspacePath
} from '@/shared/lib';

export type MarkdownView = 'rendered' | 'raw';
export type MarkdownOpenOrigin = 'jump' | 'strip';

const MARKDOWN_EXTENSIONS = new Set(['md', 'mdx', 'markdown', 'mdown', 'mkd']);

export function isMarkdownFile(fileName: string | null | undefined): boolean {
  const name = (fileName ?? '').trim().toLocaleLowerCase();
  const dot = name.lastIndexOf('.');
  if (dot < 1) return false;
  return MARKDOWN_EXTENSIONS.has(name.slice(dot + 1));
}

export function isHtmlFile(fileName: string | null | undefined): boolean {
  const name = (fileName ?? '').trim().toLocaleLowerCase();
  return name.endsWith('.html') || name.endsWith('.htm');
}

export function markdownPreviewDefault(
  fileName: string | null | undefined,
  origin: MarkdownOpenOrigin
): MarkdownView {
  if (!isMarkdownFile(fileName)) return 'raw';
  return origin === 'strip' ? 'raw' : 'rendered';
}

const FRONTMATTER = /^---\r?\n(?:.*\r?\n)*?(?:---|\.\.\.)[ \t]*(?:\r?\n|$)(?:[ \t]*\r?\n)*/;

export function splitFrontmatter(markdown: string): { frontmatter: string; body: string } {
  const frontmatter = FRONTMATTER.exec(markdown)?.[0] ?? '';
  return { frontmatter, body: markdown.slice(frontmatter.length) };
}

export function frontmatterRows(frontmatter: string): [string, string][] {
  const rows: [string, string][] = [];
  for (const line of frontmatter.split(/\r?\n/).slice(1)) {
    if (/^(?:---|\.\.\.)[ \t]*$/.test(line)) break;
    if (!line.trim() || line.startsWith('#')) continue;
    const key = /^([^\s:#][^:]*):(?:[ \t]+(.*)|[ \t]*)$/.exec(line);
    if (key) rows.push([key[1].trim(), (key[2] ?? '').trim()]);
    else if (rows.length > 0) {
      const row = rows[rows.length - 1];
      row[1] = row[1] ? `${row[1]}\n${line.trim()}` : line.trim();
    }
  }
  return rows;
}

export function toggleTaskCheckbox(markdown: string, offset: number): string {
  const mark = markdown[offset];
  if (markdown[offset - 1] !== '[' || markdown[offset + 1] !== ']' || !/^[ xX]$/.test(mark ?? '')) {
    throw new Error(`No task checkbox at offset ${offset}`);
  }
  return markdown.slice(0, offset) + (mark === ' ' ? 'x' : ' ') + markdown.slice(offset + 1);
}

export function toggleTaskAt(
  markdown: string,
  offsets: readonly number[],
  index: number,
  boxesOnScreen: number,
  nowChecked: boolean
): string | null {
  const offset = offsets[index];
  if (
    offsets.length !== boxesOnScreen ||
    offset === undefined ||
    (markdown[offset] !== ' ') === nowChecked
  ) {
    return null;
  }
  return toggleTaskCheckbox(markdown, offset);
}

export type MarkdownImageTarget =
  | { kind: 'file'; path: string }
  | { kind: 'https' | 'http'; url: string };

export function markdownImageTarget(
  markdownPath: string,
  projectRoot: string | null | undefined,
  href: string | undefined
): MarkdownImageTarget | null {
  const value = href?.trim() ?? '';
  if (/^https:/i.test(value)) return { kind: 'https', url: value };
  if (/^http:/i.test(value)) return { kind: 'http', url: value };
  if (!value || value.startsWith('#') || /^[a-z][a-z0-9+.-]*:/i.test(value)) return null;
  let path = value.replace(/[?#].*$/, '');
  try {
    path = decodeURI(path);
  } catch {
    // Keep malformed escape as written.
  }
  if (path.startsWith('/') || !projectRoot) return null;
  const remoteDoc = parseRemoteWorkspacePath(markdownPath);
  const remoteRoot = parseRemoteWorkspacePath(projectRoot);
  if (remoteDoc?.machine !== remoteRoot?.machine) return null;
  const parts = (remoteDoc?.path ?? markdownPath).split('/').slice(0, -1);
  for (const part of path.split('/')) {
    if (part === '..') parts.pop();
    else if (part && part !== '.') parts.push(part);
  }
  const file = `/${parts.filter(Boolean).join('/')}`;
  const rootDir = `${(remoteRoot?.path ?? projectRoot).replace(/\/+$/, '')}/`;
  if (!file.startsWith(rootDir)) return null;
  return {
    kind: 'file',
    path: remoteDoc ? encodeRemoteWorkspacePath(remoteDoc.machine, file) : file
  };
}

const FETCHING_ATTRIBUTES = new Set(['srcset', 'style', 'background']);

export function withoutFetchingAttributes(
  attributes: Record<string, string>
): Record<string, string> {
  return Object.fromEntries(
    Object.entries(attributes).filter(([name]) => !FETCHING_ATTRIBUTES.has(name.toLowerCase()))
  );
}

export function rasterImageMimeType(fileName: string | null | undefined): string | null {
  const extension = fileName?.split('.').at(-1)?.toLowerCase();
  if (extension === 'png') return 'image/png';
  if (extension === 'jpg' || extension === 'jpeg') return 'image/jpeg';
  if (extension === 'gif') return 'image/gif';
  if (extension === 'webp') return 'image/webp';
  if (extension === 'bmp') return 'image/bmp';
  if (extension === 'ico') return 'image/x-icon';
  if (extension === 'avif') return 'image/avif';
  return null;
}

// ── Rich GFM Block/Inline Parser for SourceMarkdownPreview ──────────────────

export type PreviewInline =
  | { kind: 'text'; text: string }
  | { kind: 'code'; text: string }
  | { kind: 'strong'; text: string }
  | { kind: 'em'; text: string }
  | { kind: 'del'; text: string }
  | { kind: 'link'; label: string; href: string }
  | { kind: 'image'; alt: string; href: string };

export interface PreviewListItem {
  task: boolean;
  checked: boolean;
  checkboxOffset: number | null;
  inlines: PreviewInline[];
}

export type AlertTone = 'note' | 'tip' | 'important' | 'warning' | 'caution';

export type PreviewBlock =
  | { kind: 'heading'; level: number; inlines: PreviewInline[] }
  | { kind: 'paragraph'; inlines: PreviewInline[] }
  | { kind: 'code'; language: string; code: string }
  | { kind: 'quote'; lines: PreviewInline[][] }
  | { kind: 'alert'; tone: AlertTone; title: string; lines: PreviewInline[][] }
  | { kind: 'list'; ordered: boolean; items: PreviewListItem[] }
  | { kind: 'table'; headers: PreviewInline[][]; aligns: Array<'left' | 'center' | 'right'>; rows: PreviewInline[][][] }
  | { kind: 'rule' };

export function parsePreviewInlines(text: string): PreviewInline[] {
  const out: PreviewInline[] = [];
  const pattern =
    /!\[([^\]]*)\]\(([^)\s]+)\)|`([^`]+)`|\[([^\]]+)\]\(([^)\s]+)\)|\*\*([^*]+)\*\*|~~([^~]+)~~|\*([^*]+)\*|(https?:\/\/[^\s<>)]+)/g;
  let lastIndex = 0;
  let match: RegExpExecArray | null;

  while ((match = pattern.exec(text)) !== null) {
    if (match.index > lastIndex) {
      out.push({ kind: 'text', text: text.slice(lastIndex, match.index) });
    }
    if (match[1] !== undefined && match[2] !== undefined) {
      out.push({ kind: 'image', alt: match[1], href: match[2] });
    } else if (match[3] !== undefined) {
      out.push({ kind: 'code', text: match[3] });
    } else if (match[4] !== undefined && match[5] !== undefined) {
      out.push({ kind: 'link', label: match[4], href: match[5] });
    } else if (match[6] !== undefined) {
      out.push({ kind: 'strong', text: match[6] });
    } else if (match[7] !== undefined) {
      out.push({ kind: 'del', text: match[7] });
    } else if (match[8] !== undefined) {
      out.push({ kind: 'em', text: match[8] });
    } else if (match[9] !== undefined) {
      out.push({ kind: 'link', label: match[9], href: match[9] });
    }
    lastIndex = match.index + match[0].length;
  }

  if (lastIndex < text.length) {
    out.push({ kind: 'text', text: text.slice(lastIndex) });
  }
  return out;
}

function splitTableRow(line: string): string[] {
  const trimmed = line.trim().replace(/^\|/, '').replace(/\|$/, '');
  return trimmed.split('|').map((cell) => cell.trim());
}

function parseTableAlignments(line: string): Array<'left' | 'center' | 'right'> | null {
  const cells = splitTableRow(line);
  if (cells.length === 0) return null;
  const aligns: Array<'left' | 'center' | 'right'> = [];
  for (const cell of cells) {
    if (!/^:?-{3,}:?$/.test(cell)) return null;
    if (cell.startsWith(':') && cell.endsWith(':')) aligns.push('center');
    else if (cell.endsWith(':')) aligns.push('right');
    else aligns.push('left');
  }
  return aligns;
}

/** Parses Markdown body while tracking exact checkbox character offsets relative to `baseOffset`. */
export function parsePreviewMarkdown(
  body: string,
  baseOffset = 0
): { blocks: PreviewBlock[]; checkboxOffsets: number[] } {
  const lineEntries: Array<{ text: string; start: number }> = [];
  for (const match of body.matchAll(/[^\r\n]*(?:\r\n|\r|\n|$)/g)) {
    if (match[0] === '' && match.index === body.length && lineEntries.length > 0) break;
    lineEntries.push({
      start: baseOffset + match.index,
      text: match[0].replace(/[\r\n]+$/, '')
    });
  }

  const blocks: PreviewBlock[] = [];
  const checkboxOffsets: number[] = [];
  let i = 0;

  while (i < lineEntries.length) {
    const line = lineEntries[i].text;
    if (line.trim() === '') {
      i += 1;
      continue;
    }

    const fence = /^(`{3,}|~{3,})(.*)$/.exec(line.trim());
    if (fence) {
      const marker = fence[1][0];
      const language = fenceLanguage(fence[2] ?? '');
      const codeLines: string[] = [];
      i += 1;
      while (i < lineEntries.length && !lineEntries[i].text.trim().startsWith(marker.repeat(3))) {
        codeLines.push(lineEntries[i].text);
        i += 1;
      }
      if (i < lineEntries.length) i += 1;
      blocks.push({ kind: 'code', language, code: codeLines.join('\n') });
      continue;
    }

    if (/^(\s*[-*_]\s*){3,}$/.test(line)) {
      blocks.push({ kind: 'rule' });
      i += 1;
      continue;
    }

    const heading = /^(#{1,6})\s+(.+)$/.exec(line.trim());
    if (heading) {
      blocks.push({
        kind: 'heading',
        level: heading[1].length,
        inlines: parsePreviewInlines(heading[2].trim())
      });
      i += 1;
      continue;
    }

    // GFM Table
    if (line.includes('|') && i + 1 < lineEntries.length) {
      const aligns = parseTableAlignments(lineEntries[i + 1].text);
      if (aligns) {
        const headers = splitTableRow(line).map(parsePreviewInlines);
        const rows: PreviewInline[][][] = [];
        i += 2;
        while (i < lineEntries.length && lineEntries[i].text.trim() !== '' && lineEntries[i].text.includes('|')) {
          rows.push(splitTableRow(lineEntries[i].text).map(parsePreviewInlines));
          i += 1;
        }
        blocks.push({ kind: 'table', headers, aligns, rows });
        continue;
      }
    }

    // Blockquote / GitHub Alert
    if (/^\s*>\s?/.test(line)) {
      const rawLines: string[] = [];
      while (i < lineEntries.length && /^\s*>\s?/.test(lineEntries[i].text)) {
        rawLines.push(lineEntries[i].text.replace(/^\s*>\s?/, ''));
        i += 1;
      }
      const alertMatch = /^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\s*$/i.exec(rawLines[0]?.trim() ?? '');
      if (alertMatch) {
        const tone = alertMatch[1].toLowerCase() as AlertTone;
        const title = tone.charAt(0).toUpperCase() + tone.slice(1);
        blocks.push({
          kind: 'alert',
          tone,
          title,
          lines: rawLines.slice(1).filter((l) => l.trim().length > 0).map(parsePreviewInlines)
        });
      } else {
        blocks.push({ kind: 'quote', lines: rawLines.map(parsePreviewInlines) });
      }
      continue;
    }

    // Lists + task checkboxes
    if (/^\s*[-*+]\s+/.test(line) || /^\s*\d+\.\s+/.test(line)) {
      const ordered = /^\s*\d+\.\s+/.test(line);
      const itemRegex = ordered ? /^(\s*\d+\.\s+)(.*)$/ : /^(\s*[-*+]\s+)(.*)$/;
      const items: PreviewListItem[] = [];
      while (i < lineEntries.length) {
        const entry = lineEntries[i];
        const m = itemRegex.exec(entry.text);
        if (!m) break;
        const prefixLen = m[1].length;
        const rest = m[2];
        const taskMatch = /^\[([ xX])\]\s+(.*)$/.exec(rest);
        if (taskMatch) {
          const offset = entry.start + prefixLen + 1;
          checkboxOffsets.push(offset);
          items.push({
            task: true,
            checked: taskMatch[1] !== ' ',
            checkboxOffset: offset,
            inlines: parsePreviewInlines(taskMatch[2])
          });
        } else {
          items.push({
            task: false,
            checked: false,
            checkboxOffset: null,
            inlines: parsePreviewInlines(rest)
          });
        }
        i += 1;
      }
      blocks.push({ kind: 'list', ordered, items });
      continue;
    }

    const para: string[] = [];
    while (
      i < lineEntries.length &&
      lineEntries[i].text.trim() !== '' &&
      !/^(`{3,}|~{3,})/.test(lineEntries[i].text.trim()) &&
      !/^#{1,6}\s+/.test(lineEntries[i].text.trim()) &&
      !/^\s*>\s?/.test(lineEntries[i].text) &&
      !/^\s*[-*+]\s+/.test(lineEntries[i].text) &&
      !/^\s*\d+\.\s+/.test(lineEntries[i].text)
    ) {
      para.push(lineEntries[i].text);
      i += 1;
    }
    blocks.push({ kind: 'paragraph', inlines: parsePreviewInlines(para.join('\n')) });
  }

  return { blocks, checkboxOffsets };
}
