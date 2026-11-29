/**
 * Pure block/inline parser for safe markdown rendering (PR descriptions, comments, reviews).
 * Zero HTML injection: every block and inline segment renders as plain Svelte DOM nodes.
 */
import { fenceLanguage } from '@/shared/lib';

export type MarkdownInline =
  | { kind: 'text'; text: string }
  | { kind: 'code'; text: string }
  | { kind: 'strong'; text: string }
  | { kind: 'em'; text: string }
  | { kind: 'link'; label: string; href: string };

export type MarkdownBlock =
  | { kind: 'heading'; level: number; inlines: MarkdownInline[] }
  | { kind: 'paragraph'; inlines: MarkdownInline[] }
  | { kind: 'code'; language: string; code: string }
  | { kind: 'quote'; lines: MarkdownInline[][] }
  | { kind: 'list'; ordered: boolean; items: MarkdownInline[][] }
  | { kind: 'rule' };

function isSafeHref(raw: string): boolean {
  const trimmed = raw.trim().toLowerCase();
  return trimmed.startsWith('https://') || trimmed.startsWith('http://') || trimmed.startsWith('mailto:');
}

export function parseMarkdownInlines(text: string): MarkdownInline[] {
  const out: MarkdownInline[] = [];
  const pattern = /`([^`]+)`|\[([^\]]+)\]\(([^)\s]+)\)|\*\*([^*]+)\*\*|\*([^*]+)\*|(https?:\/\/[^\s<>)]+)/g;
  let lastIndex = 0;
  let match: RegExpExecArray | null;

  while ((match = pattern.exec(text)) !== null) {
    if (match.index > lastIndex) {
      out.push({ kind: 'text', text: text.slice(lastIndex, match.index) });
    }
    if (match[1] !== undefined) {
      out.push({ kind: 'code', text: match[1] });
    } else if (match[2] !== undefined && match[3] !== undefined) {
      if (isSafeHref(match[3])) {
        out.push({ kind: 'link', label: match[2], href: match[3] });
      } else {
        out.push({ kind: 'text', text: match[2] });
      }
    } else if (match[4] !== undefined) {
      out.push({ kind: 'strong', text: match[4] });
    } else if (match[5] !== undefined) {
      out.push({ kind: 'em', text: match[5] });
    } else if (match[6] !== undefined) {
      out.push({ kind: 'link', label: match[6], href: match[6] });
    }
    lastIndex = match.index + match[0].length;
  }

  if (lastIndex < text.length) {
    out.push({ kind: 'text', text: text.slice(lastIndex) });
  }
  return out;
}

export function parseMarkdownBlocks(input: string): MarkdownBlock[] {
  const lines = input.replace(/\r\n/g, '\n').split('\n');
  const blocks: MarkdownBlock[] = [];
  let i = 0;

  while (i < lines.length) {
    const line = lines[i];
    if (line.trim() === '') {
      i += 1;
      continue;
    }

    const fence = /^```(.*)$/.exec(line.trim());
    if (fence) {
      const language = fenceLanguage(fence[1] ?? '');
      const codeLines: string[] = [];
      i += 1;
      while (i < lines.length && !lines[i].trim().startsWith('```')) {
        codeLines.push(lines[i]);
        i += 1;
      }
      if (i < lines.length) i += 1;
      blocks.push({ kind: 'code', language, code: codeLines.join('\n') });
      continue;
    }

    if (/^(\s*[-*_]\s*){3,}$/.test(line)) {
      blocks.push({ kind: 'rule' });
      i += 1;
      continue;
    }

    const heading = /^(#{1,4})\s+(.+)$/.exec(line.trim());
    if (heading) {
      blocks.push({
        kind: 'heading',
        level: heading[1].length,
        inlines: parseMarkdownInlines(heading[2].trim())
      });
      i += 1;
      continue;
    }

    if (/^\s*>\s?/.test(line)) {
      const quoted: MarkdownInline[][] = [];
      while (i < lines.length && /^\s*>\s?/.test(lines[i])) {
        quoted.push(parseMarkdownInlines(lines[i].replace(/^\s*>\s?/, '')));
        i += 1;
      }
      blocks.push({ kind: 'quote', lines: quoted });
      continue;
    }

    if (/^\s*[-*+]\s+/.test(line) || /^\s*\d+\.\s+/.test(line)) {
      const ordered = /^\s*\d+\.\s+/.test(line);
      const itemRegex = ordered ? /^\s*\d+\.\s+(.*)$/ : /^\s*[-*+]\s+(.*)$/;
      const items: MarkdownInline[][] = [];
      while (i < lines.length) {
        const m = itemRegex.exec(lines[i]);
        if (!m) break;
        items.push(parseMarkdownInlines(m[1]));
        i += 1;
      }
      blocks.push({ kind: 'list', ordered, items });
      continue;
    }

    const para: string[] = [];
    while (
      i < lines.length &&
      lines[i].trim() !== '' &&
      !/^```/.test(lines[i].trim()) &&
      !/^#{1,4}\s+/.test(lines[i].trim()) &&
      !/^\s*>\s?/.test(lines[i]) &&
      !/^\s*[-*+]\s+/.test(lines[i]) &&
      !/^\s*\d+\.\s+/.test(lines[i])
    ) {
      para.push(lines[i]);
      i += 1;
    }
    blocks.push({ kind: 'paragraph', inlines: parseMarkdownInlines(para.join('\n')) });
  }

  return blocks;
}
