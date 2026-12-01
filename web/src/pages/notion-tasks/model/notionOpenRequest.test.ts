import assert from 'node:assert/strict';
import test from 'node:test';
import type { NotionDetailPageDto } from '@/shared/api';
import {
  resolveNotionOpenRequest,
  type NotionOpenRequestTransport
} from './notionOpenRequest.ts';
import type { NotionTaskRow, NotionTaskSettings } from './notionTasksModel.ts';

const CONNECTED: NotionTaskSettings = {
  dataSourceId: '11111111-1111-1111-1111-111111111111',
  hasToken: true,
  generation: 1,
  state: 'ready',
  error: null
};

const DISCONNECTED: NotionTaskSettings = {
  dataSourceId: '',
  hasToken: false,
  generation: 1,
  state: 'unconfigured',
  error: null
};

const SAMPLE_TASK: NotionTaskRow = {
  sourceId: CONNECTED.dataSourceId,
  sourceTaskId: '22222222-2222-2222-2222-222222222222',
  taskKey: 'TSK-1734',
  title: '[TSK-1734] Polish native chat',
  titleHasKeyPrefix: false,
  projectId: 'proj-1',
  project: 'Assembly',
  status: 'Doing',
  priority: 'High',
  assignee: null,
  dueDate: null,
  sourceUrl: 'https://www.notion.so/22222222222222222222222222222222',
  fetchedAtMs: 1
};

const UNUSED_TRANSPORT: NotionOpenRequestTransport = {
  async searchTasks() {
    throw new Error('searchTasks should not have been called');
  },
  async fetchDetailPage() {
    throw new Error('fetchDetailPage should not have been called');
  }
};

test('Kind 2: Notion page link falls back to browser when Notion is disconnected', async () => {
  const url = 'https://app.notion.com/p/409394b0689d8197a38efdfb8d400f84';
  const result = await resolveNotionOpenRequest(
    { taskId: '409394b0-689d-8197-a38e-fdfb8d400f84', url },
    { tasks: [], settings: DISCONNECTED },
    UNUSED_TRANSPORT,
    new AbortController().signal
  );
  assert.deepEqual(result, { kind: 'open-browser', url });
});

test('Kind 2: non-task Notion page link falls back to browser on notion_source_mismatch', async () => {
  const url = 'https://app.notion.com/p/41e394b0689d812d8e77da536e185228';
  const result = await resolveNotionOpenRequest(
    { taskId: '41e394b0-689d-812d-8e77-da536e185228', url },
    { tasks: [], settings: CONNECTED },
    {
      ...UNUSED_TRANSPORT,
      async fetchDetailPage() {
        throw Object.assign(new Error('not in database'), { code: 'notion_source_mismatch' });
      }
    },
    new AbortController().signal
  );
  assert.deepEqual(result, { kind: 'open-browser', url });
});

test('Kind 2: Notion task page link opens task viewer from detail properties when not in current page', async () => {
  const url = 'https://www.notion.so/33333333333333333333333333333333';
  const page: NotionDetailPageDto = {
    operationId: 'op-1',
    revision: 'rev-1',
    properties: {
      Name: { type: 'title', title: [{ plain_text: 'Fix thumbnail spinner' }] },
      ID: { type: 'unique_id', unique_id: { prefix: 'TSK', number: 1800 } },
      Status: { type: 'status', status: { name: 'Doing' } },
      Priority: { type: 'select', select: { name: 'High' } }
    },
    blocks: [],
    comments: [],
    next: null,
    bodyComplete: true,
    commentsUnavailable: false
  };
  const result = await resolveNotionOpenRequest(
    { taskId: '33333333-3333-3333-3333-333333333333', url },
    { tasks: [], settings: CONNECTED },
    {
      ...UNUSED_TRANSPORT,
      async fetchDetailPage(source) {
        assert.equal(source.dataSourceId, CONNECTED.dataSourceId);
        assert.equal(source.pageId, '33333333-3333-3333-3333-333333333333');
        return page;
      }
    },
    new AbortController().signal
  );
  assert.equal(result.kind, 'open-task');
  assert.equal(result.task.sourceTaskId, '33333333-3333-3333-3333-333333333333');
  assert.equal(result.task.taskKey, 'TSK-1800');
  assert.equal(result.task.title, '[TSK-1800] Fix thumbnail spinner');
  assert.equal(result.task.status, 'Doing');
  assert.equal(result.task.priority, 'High');
  assert.equal(result.task.sourceUrl, url);
});

test('Kind 2: bare TSK-XXXX token searches unfiltered cache and opens matching task', async () => {
  const searched: string[] = [];
  const result = await resolveNotionOpenRequest(
    { taskId: 'TSK-1734', url: null },
    { tasks: [], settings: CONNECTED },
    {
      ...UNUSED_TRANSPORT,
      async searchTasks(query) {
        searched.push(query);
        return [SAMPLE_TASK];
      }
    },
    new AbortController().signal
  );
  assert.deepEqual(searched, ['TSK-1734']);
  assert.deepEqual(result, { kind: 'open-task', task: SAMPLE_TASK });
});
