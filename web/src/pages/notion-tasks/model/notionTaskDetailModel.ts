/**
 * Paginated Notion detail reader + edit helpers backed by `.NET` `notion/*` RPCs.
 * Pure transport-injected helpers live here too so Kind 1 cancellation tests run directly in Node.
 */

import {
  appendNotionTaskTextWire,
  fetchNotionTaskDetailPage,
  updateNotionTaskBlockWire,
  updateNotionTaskPropertyWire,
  uploadNotionTaskImage,
  type NotionEditReceiptDto,
  type NotionTaskRefDto,
  type NotionWireEditableProperty
} from '@/shared/api';
import { loadNotionDetailPagesWithTransport } from './notionDetailLoader.ts';
import {
  wireEditableBlockKind,
  type NotionTaskBlock,
  type NotionTaskDetail
} from './notionDetailMapper.ts';

function assertNotAborted(signal: AbortSignal): void {
  if (signal.aborted) {
    throw signal.reason ?? new DOMException('Task closed', 'AbortError');
  }
}

function assertReceiptConfirmed(receipt: NotionEditReceiptDto): NotionEditReceiptDto {
  if (receipt.state === 'confirmed' || receipt.state === 'cache_stale') {
    return receipt;
  }
  throw new Error(receipt.error || `Notion edit state was ${receipt.state}.`);
}

export async function readNotionTaskDetail(
  source: NotionTaskRefDto,
  signal: AbortSignal
): Promise<NotionTaskDetail> {
  return await loadNotionDetailPagesWithTransport(source, fetchNotionTaskDetailPage, signal);
}

export async function updateNotionTaskStatus(
  source: NotionTaskRefDto,
  status: string,
  observedRevision: string,
  signal: AbortSignal
): Promise<NotionEditReceiptDto> {
  assertNotAborted(signal);
  const receipt = await updateNotionTaskPropertyWire(
    { source, property: 'Status', value: status, observedRevision },
    { signal }
  );
  assertNotAborted(signal);
  return assertReceiptConfirmed(receipt);
}

export async function updateNotionTaskProperty(
  source: NotionTaskRefDto,
  property: NotionWireEditableProperty,
  value: string,
  observedRevision: string,
  signal: AbortSignal
): Promise<NotionEditReceiptDto> {
  assertNotAborted(signal);
  const receipt = await updateNotionTaskPropertyWire(
    { source, property, value, observedRevision },
    { signal }
  );
  assertNotAborted(signal);
  return assertReceiptConfirmed(receipt);
}

export async function updateNotionBlock(
  source: NotionTaskRefDto,
  block: Pick<NotionTaskBlock, 'id' | 'kind' | 'plainText' | 'checked'>,
  change: { markdown: string } | { checked: boolean },
  observedRevision: string,
  signal: AbortSignal
): Promise<NotionEditReceiptDto> {
  assertNotAborted(signal);
  const wireKind = wireEditableBlockKind(block.kind);
  if (!wireKind) {
    throw new Error('This block type cannot be edited here.');
  }
  const text = 'markdown' in change ? change.markdown : block.plainText;
  const checked =
    wireKind === 'todo'
      ? 'checked' in change
        ? change.checked
        : block.checked ?? false
      : null;
  const receipt = await updateNotionTaskBlockWire(
    {
      source,
      blockId: block.id,
      kind: wireKind,
      text,
      checked,
      observedRevision
    },
    { signal }
  );
  assertNotAborted(signal);
  return assertReceiptConfirmed(receipt);
}

export async function appendNotionTaskText(
  source: NotionTaskRefDto,
  markdown: string,
  signal: AbortSignal
): Promise<NotionEditReceiptDto> {
  assertNotAborted(signal);
  const receipt = await appendNotionTaskTextWire({ source, markdown }, { signal });
  assertNotAborted(signal);
  return assertReceiptConfirmed(receipt);
}

export async function appendNotionTaskImage(
  source: NotionTaskRefDto,
  file: File,
  signal: AbortSignal
): Promise<NotionEditReceiptDto> {
  assertNotAborted(signal);
  const bytes = new Uint8Array(await file.arrayBuffer());
  assertNotAborted(signal);
  const receipt = await uploadNotionTaskImage(source, file.type || 'image/png', bytes, { signal });
  assertNotAborted(signal);
  return assertReceiptConfirmed(receipt);
}
