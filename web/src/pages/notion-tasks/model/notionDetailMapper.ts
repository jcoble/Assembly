/**
 * Pure converter from `.NET` `NotionDetailReader` raw Notion JSON (`DetailPage[]`) into
 * `NotionTaskDetail` structures consumed by `NotionTaskViewer.svelte`.
 */

import type {
  NotionDetailPageDto,
  NotionWireBlockDto,
  NotionWireEditableBlockKind
} from '@/shared/api';

export interface NotionTaskProperty {
  name: string;
  kind:
    | 'status'
    | 'select'
    | 'multi_select'
    | 'date'
    | 'relation'
    | 'people'
    | 'text'
    | 'url'
    | 'checkbox'
    | 'number'
    | 'unique_id'
    | 'created_time'
    | 'last_edited_time'
    | 'files'
    | 'other';
  values: string[];
  links: (string | null)[];
}

export interface NotionTaskBlock {
  id: string;
  kind: string;
  markdown: string;
  plainText: string;
  checked: boolean | null;
  icon: string | null;
  imageUrl: string | null;
  imageCaption: string | null;
  children: NotionTaskBlock[];
}

export interface NotionTaskComment {
  author: string;
  created: string;
  text: string;
}

export interface NotionTaskDetail {
  revision: string;
  properties: NotionTaskProperty[];
  body: NotionTaskBlock[];
  comments: NotionTaskComment[];
  commentsUnavailable: boolean;
}

function asRecord(value: unknown): Record<string, unknown> | null {
  return value && typeof value === 'object' && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

function richTextPlain(rich: unknown): string {
  if (!Array.isArray(rich)) return '';
  let out = '';
  for (const item of rich) {
    const obj = asRecord(item);
    if (!obj) continue;
    if (typeof obj.plain_text === 'string') {
      out += obj.plain_text;
      continue;
    }
    const text = asRecord(obj.text);
    if (text && typeof text.content === 'string') {
      out += text.content;
      continue;
    }
    const mention = asRecord(obj.mention);
    if (mention) {
      const page = asRecord(mention.page);
      if (page && typeof page.id === 'string') {
        out += `https://www.notion.so/${page.id.replaceAll('-', '')}`;
        continue;
      }
      const date = asRecord(mention.date);
      if (date && typeof date.start === 'string') {
        out += date.start;
      }
    }
  }
  return out;
}

function richTextMarkdown(rich: unknown): string {
  if (!Array.isArray(rich)) return '';
  let out = '';
  for (const item of rich) {
    const obj = asRecord(item);
    if (!obj) continue;
    const plain =
      typeof obj.plain_text === 'string'
        ? obj.plain_text
        : typeof asRecord(obj.text)?.content === 'string'
          ? String(asRecord(obj.text)?.content)
          : richTextPlain([obj]);
    if (!plain) continue;
    let formatted = plain;
    const ann = asRecord(obj.annotations);
    if (ann) {
      if (ann.code === true) formatted = `\`${plain}\``;
      if (ann.bold === true) formatted = `**${formatted}**`;
      if (ann.italic === true) formatted = `*${formatted}*`;
      if (ann.strikethrough === true) formatted = `~~${formatted}~~`;
    }
    if (typeof obj.href === 'string' && /^https?:\/\//i.test(obj.href)) {
      formatted = `[${formatted}](${obj.href})`;
    }
    out += formatted;
  }
  return out;
}

function extractImageUrl(content: Record<string, unknown>): string | null {
  const file = asRecord(content.file);
  if (file && typeof file.url === 'string' && file.url) return file.url;
  const external = asRecord(content.external);
  if (external && typeof external.url === 'string' && external.url) return external.url;
  return null;
}

function renderTableMarkdown(block: NotionWireBlockDto): string {
  const rows = block.children ?? [];
  if (rows.length === 0) return '';
  const hasHeader = block.content.has_column_header === true;
  const lines: string[] = [];
  for (let i = 0; i < rows.length; i += 1) {
    const row = rows[i];
    const cells = Array.isArray(row.content.cells) ? row.content.cells : [];
    const values = cells.map((cell) => richTextPlain(cell).replaceAll('|', '\\|'));
    if (i === 0 && !hasHeader && values.length > 0) {
      lines.push(`| ${values.map(() => '').join(' | ')} |`);
      lines.push(`| ${values.map(() => '---').join(' | ')} |`);
    }
    lines.push(`| ${values.join(' | ')} |`);
    if (i === 0 && hasHeader && values.length > 0) {
      lines.push(`| ${values.map(() => '---').join(' | ')} |`);
    }
  }
  return lines.join('\n');
}

export function mapNotionWireBlock(block: NotionWireBlockDto): NotionTaskBlock {
  const content = asRecord(block.content) ?? {};
  const kind = block.kind || 'paragraph';
  const plainText = richTextPlain(content.rich_text);
  let markdown = richTextMarkdown(content.rich_text);
  let imageUrl: string | null = null;
  let imageCaption: string | null = null;
  let children = (block.children ?? []).map(mapNotionWireBlock);

  if (kind === 'code') {
    const language = typeof content.language === 'string' ? content.language : '';
    markdown = `\`\`\`${language}\n${plainText}\n\`\`\``;
  } else if (kind === 'image') {
    imageUrl = extractImageUrl(content);
    const caption = richTextPlain(content.caption).trim();
    imageCaption = caption || null;
    markdown = imageUrl ? `![${caption || 'Image'}](${imageUrl})` : caption || 'Image';
  } else if (kind === 'table') {
    markdown = renderTableMarkdown(block);
    children = [];
  } else if (kind === 'bookmark' || kind === 'embed' || kind === 'link_preview') {
    const url = typeof content.url === 'string' ? content.url : '';
    const caption = richTextPlain(content.caption).trim();
    markdown = url ? `[${caption || url}](${url})` : caption;
  }

  const iconObj = asRecord(content.icon);
  const icon = iconObj && typeof iconObj.emoji === 'string' ? iconObj.emoji : null;
  const checked = kind === 'to_do' ? content.checked === true : null;

  return {
    id: block.id,
    kind,
    markdown,
    plainText,
    checked,
    icon,
    imageUrl,
    imageCaption,
    children
  };
}

export function parseNotionProperties(raw: Record<string, unknown> | null): NotionTaskProperty[] {
  if (!raw) return [];
  const list: NotionTaskProperty[] = [];
  for (const [name, entry] of Object.entries(raw)) {
    const prop = asRecord(entry);
    if (!prop || typeof prop.type !== 'string') continue;
    const type = prop.type;
    if (type === 'title') continue;
    const payload = prop[type];
    const values: string[] = [];
    const links: (string | null)[] = [];
    let kind: NotionTaskProperty['kind'] = 'other';

    if (type === 'status' || type === 'select') {
      kind = type;
      const obj = asRecord(payload);
      if (obj && typeof obj.name === 'string' && obj.name) {
        values.push(obj.name);
        links.push(null);
      }
    } else if (type === 'multi_select') {
      kind = 'multi_select';
      if (Array.isArray(payload)) {
        for (const item of payload) {
          const obj = asRecord(item);
          if (obj && typeof obj.name === 'string' && obj.name) {
            values.push(obj.name);
            links.push(null);
          }
        }
      }
    } else if (type === 'date') {
      kind = 'date';
      const obj = asRecord(payload);
      if (obj && typeof obj.start === 'string' && obj.start) {
        values.push(obj.start);
        links.push(null);
        if (typeof obj.end === 'string' && obj.end) {
          values.push(obj.end);
          links.push(null);
        }
      }
    } else if (type === 'relation') {
      kind = 'relation';
      if (Array.isArray(payload)) {
        for (const item of payload) {
          const obj = asRecord(item);
          if (obj && typeof obj.id === 'string' && obj.id) {
            const compact = obj.id.replaceAll('-', '');
            values.push(obj.id);
            links.push(`https://www.notion.so/${compact}`);
          }
        }
      }
    } else if (type === 'people') {
      kind = 'people';
      if (Array.isArray(payload)) {
        for (const item of payload) {
          const obj = asRecord(item);
          const label =
            (obj && typeof obj.name === 'string' && obj.name) ||
            (obj && typeof obj.id === 'string' && obj.id) ||
            '';
          if (label) {
            values.push(label);
            links.push(null);
          }
        }
      }
    } else if (type === 'rich_text') {
      kind = 'text';
      const text = richTextPlain(payload).trim();
      if (text) {
        values.push(text);
        links.push(null);
      }
    } else if (type === 'url') {
      kind = 'url';
      if (typeof payload === 'string' && payload.trim()) {
        values.push(payload.trim());
        links.push(/^https?:\/\//i.test(payload.trim()) ? payload.trim() : null);
      }
    } else if (type === 'checkbox') {
      kind = 'checkbox';
      values.push(payload === true ? 'true' : 'false');
      links.push(null);
    } else if (type === 'number') {
      kind = 'number';
      if (typeof payload === 'number' && Number.isFinite(payload)) {
        values.push(String(payload));
        links.push(null);
      }
    } else if (type === 'unique_id') {
      kind = 'unique_id';
      const obj = asRecord(payload);
      if (obj && typeof obj.number === 'number') {
        const prefix = typeof obj.prefix === 'string' && obj.prefix ? `${obj.prefix}-` : '';
        values.push(`${prefix}${obj.number}`);
        links.push(null);
      }
    } else if (type === 'created_time' || type === 'last_edited_time') {
      kind = type;
      if (typeof payload === 'string' && payload) {
        values.push(payload);
        links.push(null);
      }
    } else if (type === 'files') {
      kind = 'files';
      if (Array.isArray(payload)) {
        for (const item of payload) {
          const obj = asRecord(item);
          if (!obj) continue;
          const fileName = typeof obj.name === 'string' && obj.name ? obj.name : 'File';
          const url = extractImageUrl(obj);
          values.push(fileName);
          links.push(url);
        }
      }
    } else if (type === 'email' || type === 'phone_number') {
      kind = 'text';
      if (typeof payload === 'string' && payload.trim()) {
        values.push(payload.trim());
        links.push(null);
      }
    } else {
      continue;
    }

    list.push({ name, kind, values, links });
  }
  return list;
}

export function parseNotionComments(rawComments: readonly Record<string, unknown>[]): NotionTaskComment[] {
  const comments: NotionTaskComment[] = [];
  for (const raw of rawComments) {
    const obj = asRecord(raw);
    if (!obj) continue;
    const authorObj = asRecord(obj.created_by);
    const author =
      (authorObj && typeof authorObj.name === 'string' && authorObj.name.trim()) ||
      (authorObj && typeof authorObj.id === 'string' && authorObj.id) ||
      'Notion user';
    const created = typeof obj.created_time === 'string' ? obj.created_time : '';
    const text = richTextMarkdown(obj.rich_text).trim();
    if (!text) continue;
    comments.push({ author, created, text });
  }
  return comments;
}

/**
 * Maps a Notion detail block `kind` to the wire kind accepted by `.NET` `NotionEdits.BlockAsync`,
 * or `null` when `.NET` does not allow editing that block kind.
 */
export function wireEditableBlockKind(kind: string): NotionWireEditableBlockKind | null {
  switch (kind) {
    case 'paragraph':
      return 'paragraph';
    case 'heading_1':
      return 'heading1';
    case 'heading_2':
      return 'heading2';
    case 'heading_3':
      return 'heading3';
    case 'bulleted_list_item':
      return 'bullet';
    case 'numbered_list_item':
      return 'numbered';
    case 'to_do':
      return 'todo';
    case 'quote':
      return 'quote';
    case 'code':
      return 'code';
    default:
      return null;
  }
}

export function assembleNotionTaskDetail(pages: readonly NotionDetailPageDto[]): NotionTaskDetail {
  const first = pages[0];
  const last = pages[pages.length - 1];
  const blocks: NotionTaskBlock[] = [];
  for (const page of pages) {
    for (const wire of page.blocks ?? []) {
      blocks.push(mapNotionWireBlock(wire));
    }
  }
  return {
    revision: last?.revision ?? first?.revision ?? '',
    properties: parseNotionProperties(first?.properties ?? null),
    body: blocks,
    comments: parseNotionComments(last?.comments ?? []),
    commentsUnavailable: Boolean(last?.commentsUnavailable)
  };
}
