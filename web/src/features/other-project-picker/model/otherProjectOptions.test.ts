import assert from 'node:assert/strict';
import test from 'node:test';
import {
  buildOtherProjectGroups,
  formatWorktreeOptionLabel,
  resolveProjectIdForObservedFolder
} from './otherProjectOptions.ts';

test('buildOtherProjectGroups filters prunable and bare worktrees (TSK-1556)', () => {
  const groups = buildOtherProjectGroups(
    [
      {
        id: 'proj-assembly',
        machine: 'local',
        rootPath: '/Users/dev/work/Assembly',
        title: 'Assembly Core'
      }
    ],
    [{ name: 'local', local: true, reachable: true }],
    {
      'proj-assembly': [
        { path: '/Users/dev/work/Assembly', branch: 'main', isMain: true },
        { path: '/Users/dev/work/worktrees/Assembly/tsk-1764', branch: 'feat/unified-projects' },
        {
          path: '/Users/dev/work/worktrees/Assembly/tsk-deleted',
          branch: 'feat/gone',
          prunable: true
        },
        { path: '/Users/dev/work/Assembly.git', branch: null, isBare: true }
      ]
    }
  );

  assert.equal(groups.length, 1);
  assert.equal(groups[0].options.length, 2);
  assert.deepEqual(
    groups[0].options.map((opt) => opt.folder),
    ['/Users/dev/work/Assembly', '/Users/dev/work/worktrees/Assembly/tsk-1764']
  );
});

test('formatWorktreeOptionLabel avoids repeating project name or folder prefix (TSK-1556)', () => {
  assert.equal(
    formatWorktreeOptionLabel(
      '/Users/dev/work/Assembly-tsk-1764',
      'feat/unified-projects',
      'Assembly Core',
      '/Users/dev/work/Assembly'
    ),
    'tsk-1764 — feat/unified-projects'
  );

  assert.equal(
    formatWorktreeOptionLabel(
      '/Users/dev/work/mac-command-bar_fix-scroll',
      'fix-scroll',
      'mac-command-bar',
      '/Users/dev/work/mac-command-bar'
    ),
    'fix-scroll'
  );

  assert.equal(
    formatWorktreeOptionLabel(
      '/Users/dev/work/worktrees/Assembly/tsk-1757',
      'lane/tsk-1757',
      'Assembly Core',
      '/Users/dev/work/Assembly'
    ),
    'tsk-1757 — lane/tsk-1757'
  );
});

test('buildOtherProjectGroups tags agentHere and isCurrent accurately across local and connected remote', () => {
  const groups = buildOtherProjectGroups(
    [
      {
        id: 'proj-assembly',
        machine: 'local',
        rootPath: '/Users/dev/work/Assembly',
        title: 'Assembly Core'
      },
      {
        id: 'proj-remote',
        machine: 'workbox-test',
        rootPath: '/home/dev/work/web-relay',
        title: 'web-relay'
      },
      {
        id: 'proj-offline',
        machine: 'offline-box',
        rootPath: '/home/dev/work/offline',
        title: 'offline'
      }
    ],
    [
      { name: 'local', local: true, reachable: true },
      { name: 'workbox-test', local: false, connected: true, reachable: true },
      { name: 'offline-box', local: false, connected: false, reachable: false }
    ],
    {
      'proj-assembly': [
        { path: '/Users/dev/work/Assembly', branch: 'main', isMain: true },
        { path: '/Users/dev/work/worktrees/Assembly/tsk-1764', branch: 'feat/unified-projects' },
        { path: '/Users/dev/work/worktrees/Assembly/tsk-1757', branch: 'lane/tsk-1757' }
      ],
      'proj-remote': [
        { path: '/home/dev/work/web-relay', branch: 'main', isMain: true },
        { path: '/home/dev/work/worktrees/web-relay/wt-1', branch: 'feat/wt-1' }
      ]
    },
    {
      currentCheckout: { machine: 'local', folder: '/Users/dev/work/Assembly/' },
      agentCwd: {
        machine: 'local',
        observedFolder: '/Users/dev/work/worktrees/Assembly/tsk-1764/'
      }
    }
  );

  assert.equal(groups.length, 2);
  assert.equal(groups[0].machine, 'local');
  assert.equal(groups[1].machine, 'workbox-test');

  const [mainOpt, wt1764, wt1757] = groups[0].options;
  assert.equal(mainOpt.isCurrent, true);
  assert.equal(mainOpt.agentHere, false);
  assert.equal(wt1764.isCurrent, false);
  assert.equal(wt1764.agentHere, true);
  assert.equal(wt1757.isCurrent, false);
  assert.equal(wt1757.agentHere, false);

  assert.equal(groups[1].options.every((opt) => !opt.agentHere && !opt.isCurrent), true);
});

test('resolveProjectIdForObservedFolder handles same-repo worktrees and cross-repo registered projects', () => {
  const projects = [
    {
      id: 'proj-assembly',
      machine: 'local',
      rootPath: '/Users/dev/work/Assembly',
      title: 'Assembly Core'
    },
    {
      id: 'proj-mcb',
      machine: 'local',
      rootPath: '/Users/dev/work/mac-command-bar',
      title: 'mac-command-bar'
    }
  ];

  assert.equal(
    resolveProjectIdForObservedFolder({
      machine: 'local',
      observedFolder: '/Users/dev/work/worktrees/Assembly/tsk-1764',
      observedRepoRoot: '/Users/dev/work/Assembly',
      sameRepo: true,
      projects,
      fallbackProjectId: 'proj-assembly'
    }),
    'proj-assembly'
  );

  assert.equal(
    resolveProjectIdForObservedFolder({
      machine: 'local',
      observedFolder: '/Users/dev/work/mac-command-bar/src',
      observedRepoRoot: '/Users/dev/work/mac-command-bar',
      sameRepo: false,
      projects,
      fallbackProjectId: 'proj-assembly'
    }),
    'proj-mcb'
  );
});
