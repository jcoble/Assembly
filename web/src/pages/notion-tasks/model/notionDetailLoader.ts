/**
 * Pure, transport-injectable flows for Notion task detail pagination and chunked image upload.
 * Kept free of runtime `@/` imports so Kind 1 cancellation and Kind 3 contract tests run directly in Node.
 */

import type {
  NotionDetailArgsDto,
  NotionDetailPageDto,
  NotionEditReceiptDto,
  NotionImageBeginDto,
  NotionImageChunkDto,
  NotionImageLeaseDto,
  NotionTaskRefDto
} from '@/shared/api';
import { assembleNotionTaskDetail, type NotionTaskDetail } from './notionDetailMapper.ts';

export const NOTION_DEFAULT_IMAGE_CHUNK_BYTES = 64 * 1024;

export interface NotionImageUploadFlowTransport {
  begin: (args: NotionImageBeginDto, options?: { signal?: AbortSignal }) => Promise<NotionImageLeaseDto>;
  chunk: (args: NotionImageChunkDto, options?: { signal?: AbortSignal }) => Promise<unknown>;
  commit: (uploadId: string, options?: { signal?: AbortSignal }) => Promise<NotionEditReceiptDto>;
  drop: (uploadId: string) => Promise<unknown>;
}

function encodeBase64(bytes: Uint8Array): string {
  let binary = '';
  const step = 0x8000;
  for (let i = 0; i < bytes.length; i += step) {
    binary += String.fromCharCode(...bytes.subarray(i, i + step));
  }
  return btoa(binary);
}

function assertActive(signal?: AbortSignal): void {
  if (signal?.aborted) {
    throw signal.reason ?? new DOMException('Notion operation aborted', 'AbortError');
  }
}

export async function loadNotionDetailPagesWithTransport(
  source: NotionTaskRefDto,
  fetchPage: (
    args: NotionDetailArgsDto,
    options?: { signal?: AbortSignal; key?: string }
  ) => Promise<NotionDetailPageDto>,
  signal: AbortSignal
): Promise<NotionTaskDetail> {
  assertActive(signal);
  const pages: NotionDetailPageDto[] = [];
  let after: string | null = null;
  const seen = new Set<string>();
  const key = `notion:detail:${source.pageId}`;

  while (true) {
    assertActive(signal);
    const page = await fetchPage(after ? { source, after } : { source }, { signal, key });
    assertActive(signal);
    pages.push(page);
    if (!page.next || seen.has(page.next)) break;
    seen.add(page.next);
    after = page.next;
  }

  return assembleNotionTaskDetail(pages);
}

export async function runNotionImageUploadWithTransport(
  source: NotionTaskRefDto,
  mime: string,
  bytes: Uint8Array,
  transport: NotionImageUploadFlowTransport,
  signal?: AbortSignal
): Promise<NotionEditReceiptDto> {
  assertActive(signal);
  const lease = await transport.begin(
    { source: { dataSourceId: source.dataSourceId, pageId: source.pageId }, mime, size: bytes.byteLength },
    { signal }
  );
  const chunkSize = lease.chunkBytes > 0 ? lease.chunkBytes : NOTION_DEFAULT_IMAGE_CHUNK_BYTES;

  try {
    assertActive(signal);
    for (let offset = 0; offset < bytes.byteLength; offset += chunkSize) {
      assertActive(signal);
      const slice = bytes.subarray(offset, Math.min(offset + chunkSize, bytes.byteLength));
      await transport.chunk(
        { uploadId: lease.uploadId, offset, data: encodeBase64(slice) },
        { signal }
      );
    }
    assertActive(signal);
    return await transport.commit(lease.uploadId, { signal });
  } catch (error) {
    try {
      await transport.drop(lease.uploadId);
    } catch {
      // Ignore cleanup drop failure after abort/error.
    }
    throw error;
  }
}
