import assert from 'node:assert/strict';
import test from 'node:test';
import type { NotionDetailPageDto, NotionImageChunkDto, NotionTaskRefDto } from '@/shared/api';
import {
  loadNotionDetailPagesWithTransport,
  runNotionImageUploadWithTransport,
  type NotionImageUploadFlowTransport
} from './notionDetailLoader.ts';
import {
  buildNotionTitleUpdate,
  decorateNotionTaskTitle,
  hasLiteralTaskKeyPrefix
} from './notionTitleCodec.ts';

const SOURCE: NotionTaskRefDto = {
  dataSourceId: '11111111-1111-1111-1111-111111111111',
  pageId: '22222222-2222-2222-2222-222222222222'
};

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

test('Kind 1: cancelling Notion image chunk upload mid-stream stops remaining chunks, drops lease, and never commits', async () => {
  const controller = new AbortController();
  const receivedChunks: NotionImageChunkDto[] = [];
  const droppedIds: string[] = [];
  let committed = false;
  const chunkGate = deferred<void>();

  const transport: NotionImageUploadFlowTransport = {
    async begin(args) {
      assert.equal(args.mime, 'image/png');
      assert.equal(args.size, 10);
      return { uploadId: 'up-1', chunkBytes: 4 };
    },
    async chunk(args) {
      receivedChunks.push(args);
      if (receivedChunks.length === 1) {
        controller.abort(new DOMException('User closed task', 'AbortError'));
        await chunkGate.promise;
      }
    },
    async commit() {
      committed = true;
      return { pageId: SOURCE.pageId, revision: '2026-11-29T00:00:00Z', state: 'confirmed', error: null };
    },
    async drop(uploadId) {
      droppedIds.push(uploadId);
    }
  };

  const payload = new Uint8Array([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
  const pending = runNotionImageUploadWithTransport(SOURCE, 'image/png', payload, transport, controller.signal);

  chunkGate.resolve();
  await assert.rejects(pending, { name: 'AbortError' });

  assert.equal(receivedChunks.length, 1);
  assert.equal(receivedChunks[0].offset, 0);
  assert.deepEqual(droppedIds, ['up-1']);
  assert.equal(committed, false);
});

test('Kind 1: aborting immediately after imageBegin resolves still drops the leased upload', async () => {
  const controller = new AbortController();
  const beginGate = deferred<{ uploadId: string; chunkBytes: number }>();
  const droppedIds: string[] = [];
  let chunksSent = 0;

  const transport: NotionImageUploadFlowTransport = {
    async begin() {
      return await beginGate.promise;
    },
    async chunk() {
      chunksSent += 1;
    },
    async commit() {
      throw new Error('should not commit');
    },
    async drop(uploadId) {
      droppedIds.push(uploadId);
    }
  };

  const pending = runNotionImageUploadWithTransport(
    SOURCE,
    'image/png',
    new Uint8Array([1, 2, 3]),
    transport,
    controller.signal
  );

  controller.abort(new DOMException('Closed before lease arrived', 'AbortError'));
  beginGate.resolve({ uploadId: 'up-late', chunkBytes: 64 * 1024 });

  await assert.rejects(pending, { name: 'AbortError' });
  assert.equal(chunksSent, 0);
  assert.deepEqual(droppedIds, ['up-late']);
});

test('Kind 1: cancelling multi-page Notion detail read between pages stops fetching remaining pages', async () => {
  const controller = new AbortController();
  const requestedCursors: Array<string | null> = [];
  const firstPageGate = deferred<NotionDetailPageDto>();

  const pending = loadNotionDetailPagesWithTransport(
    SOURCE,
    async (args) => {
      requestedCursors.push(args.after ?? null);
      if (!args.after) return await firstPageGate.promise;
      throw new Error('second page should not be requested after abort');
    },
    controller.signal
  );

  firstPageGate.resolve({
    operationId: 'op-1',
    revision: '2026-11-29T10:00:00Z',
    properties: {},
    blocks: [],
    comments: [],
    next: 'op-1:100',
    bodyComplete: false,
    commentsUnavailable: false
  });
  controller.abort(new DOMException('Switched task', 'AbortError'));

  await assert.rejects(pending, { name: 'AbortError' });
  assert.deepEqual(requestedCursors, [null]);
});

test('Kind 3: multi-page scripted notion/detail response assembles properties, blocks, and comments end-to-end', async () => {
  const controller = new AbortController();
  const pages: NotionDetailPageDto[] = [
    {
      operationId: 'op-42',
      revision: '2026-11-29T10:15:00Z',
      properties: {
        Name: { type: 'title', title: [{ plain_text: '[TSK-1736] Wave 2C' }] },
        Status: { type: 'status', status: { name: 'Doing' } },
        Priority: { type: 'select', select: { name: 'High' } }
      },
      blocks: [
        {
          id: 'b-1',
          kind: 'to_do',
          content: {
            checked: true,
            rich_text: [{ plain_text: 'Wire notionSocket', annotations: { bold: true } }]
          },
          children: []
        }
      ],
      comments: [],
      next: 'op-42:1',
      bodyComplete: false,
      commentsUnavailable: false
    },
    {
      operationId: 'op-42',
      revision: '2026-11-29T10:15:00Z',
      properties: null,
      blocks: [
        {
          id: 'b-2',
          kind: 'image',
          content: {
            external: { url: 'https://example.com/shot.png' },
            caption: [{ plain_text: 'Proof' }]
          },
          children: []
        }
      ],
      comments: [
        {
          created_by: { name: 'Jesse' },
          created_time: '2026-11-29T10:20:00Z',
          rich_text: [{ plain_text: 'Looks good' }]
        }
      ],
      next: null,
      bodyComplete: true,
      commentsUnavailable: false
    }
  ];

  let idx = 0;
  const detail = await loadNotionDetailPagesWithTransport(
    SOURCE,
    async (args) => {
      const page = pages[idx];
      idx += 1;
      if (idx === 1) assert.equal(args.after, undefined);
      else assert.equal(args.after, 'op-42:1');
      return page;
    },
    controller.signal
  );

  assert.equal(detail.revision, '2026-11-29T10:15:00Z');
  assert.deepEqual(
    detail.properties.map((p) => [p.name, p.values]),
    [
      ['Status', ['Doing']],
      ['Priority', ['High']]
    ]
  );
  assert.equal(detail.body.length, 2);
  assert.equal(detail.body[0].checked, true);
  assert.equal(detail.body[0].markdown, '**Wire notionSocket**');
  assert.equal(detail.body[1].imageUrl, 'https://example.com/shot.png');
  assert.equal(detail.comments.length, 1);
  assert.equal(detail.comments[0].author, 'Jesse');
  assert.equal(detail.comments[0].text, 'Looks good');
});

test('Kind 2: editing a Notion task with a separate unique-ID key never writes synthetic [taskKey] into the Notion title', () => {
  const rawTitle = 'Fix login redirect';
  const taskKey = 'TSK-1736';
  const row = {
    title: decorateNotionTaskTitle(rawTitle, taskKey),
    taskKey,
    titleHasKeyPrefix: hasLiteralTaskKeyPrefix(rawTitle)
  };
  assert.equal(row.title, '[TSK-1736] Fix login redirect');
  assert.equal(row.titleHasKeyPrefix, false);

  const plan = buildNotionTitleUpdate(row, 'Fix OAuth redirect');
  assert.ok(plan);
  assert.equal(plan.wireTitle, 'Fix OAuth redirect');
  assert.equal(plan.displayTitle, '[TSK-1736] Fix OAuth redirect');
  assert.equal(plan.titleHasKeyPrefix, false);

  // A page whose Notion title genuinely contained a literal [KEY] prefix keeps it.
  const literalRaw = '[TSK-12] Legacy prefixed title';
  const literalRow = {
    title: decorateNotionTaskTitle(literalRaw, 'TSK-12'),
    taskKey: 'TSK-12',
    titleHasKeyPrefix: hasLiteralTaskKeyPrefix(literalRaw)
  };
  const literalPlan = buildNotionTitleUpdate(literalRow, 'Renamed legacy title');
  assert.ok(literalPlan);
  assert.equal(literalPlan.wireTitle, '[TSK-12] Renamed legacy title');
  assert.equal(literalPlan.displayTitle, '[TSK-12] Renamed legacy title');
  assert.equal(literalPlan.titleHasKeyPrefix, true);
});
