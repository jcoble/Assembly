import assert from 'node:assert/strict';
import test from 'node:test';
import {
  evaluateParentRepoGuard,
  filterAndSortFolders,
  folderBaseName,
  normalizeFolderListingEntries,
  normalizeFolderPath,
  parentFolderPath,
  sanitizeProjectFolderSlug,
  suggestProjectTitleFromPath,
  suggestProjectTitleFromUrl,
  validateProjectFolderName,
  type FolderEntry
} from './folderFilter.ts';

test('normalizeFolderPath and parentFolderPath resolve tilde, duplicate slashes, and root cleanly', () => {
  assert.equal(normalizeFolderPath('  ~/dev//work/Assembly/  ', '/Users/jesse/'), '/Users/jesse/dev/work/Assembly');
  assert.equal(normalizeFolderPath('~', '/home/blackcolours'), '/home/blackcolours');
  assert.equal(normalizeFolderPath('/'), '/');
  assert.equal(normalizeFolderPath('///'), '/');
  assert.equal(normalizeFolderPath('~/dev/work/', ''), '~/dev/work');

  assert.equal(parentFolderPath('/Users/jesse/dev/work/Assembly/'), '/Users/jesse/dev/work');
  assert.equal(parentFolderPath('/Users'), '/');
  assert.equal(parentFolderPath('/'), '/');
  assert.equal(folderBaseName('/Users/jesse/dev/work/Assembly/'), 'Assembly');
  assert.equal(folderBaseName('/'), '/');
});

test('filterAndSortFolders ranks exact > prefix > word-boundary > substring and preserves highlight spans', () => {
  const entries: FolderEntry[] = [
    { name: 'my-assembly-lab', path: '/w/my-assembly-lab', isGit: false, alreadyAddedProjectId: null },
    { name: 'glass-ui', path: '/w/glass-ui', isGit: true, alreadyAddedProjectId: null },
    { name: 'Assembly-docs', path: '/w/Assembly-docs', isGit: false, alreadyAddedProjectId: null },
    { name: 'ass', path: '/w/ass', isGit: false, alreadyAddedProjectId: null },
    { name: 'Assembly', path: '/w/Assembly', isGit: true, alreadyAddedProjectId: 'p1' },
    { name: 'zebra', path: '/w/zebra', isGit: false, alreadyAddedProjectId: null }
  ];

  const ranked = filterAndSortFolders(entries, 'ass', false);
  assert.deepEqual(
    ranked.map((e) => [e.name, e.matchRank]),
    [
      ['ass', 0],
      ['Assembly', 1],
      ['Assembly-docs', 1],
      ['my-assembly-lab', 2],
      ['glass-ui', 3]
    ]
  );

  assert.deepEqual(ranked[1].matchSpans, [
    { text: 'Ass', matched: true },
    { text: 'embly', matched: false }
  ]);
  assert.deepEqual(ranked[4].matchSpans, [
    { text: 'gl', matched: false },
    { text: 'ass', matched: true },
    { text: '-ui', matched: false }
  ]);
});

test('filterAndSortFolders hides dotfiles by default, reveals when toggled or dot-prefixed query', () => {
  const entries: FolderEntry[] = [
    { name: '.git', path: '/w/.git', isGit: false, alreadyAddedProjectId: null },
    { name: '.config', path: '/w/.config', isGit: false, alreadyAddedProjectId: null },
    { name: 'app', path: '/w/app', isGit: true, alreadyAddedProjectId: null }
  ];

  assert.deepEqual(
    filterAndSortFolders(entries, '', false).map((e) => e.name),
    ['app']
  );

  assert.deepEqual(
    filterAndSortFolders(entries, '', true).map((e) => e.name),
    ['.config', '.git', 'app']
  );

  assert.deepEqual(
    filterAndSortFolders(entries, '.co', false).map((e) => e.name),
    ['.config']
  );
});

test('normalizeFolderListingEntries prefers entries and falls back to directories with existing-project enrichment', () => {
  const fromDirectories = normalizeFolderListingEntries(
    {
      path: '/home/dev/work',
      directories: ['/home/dev/work/Assembly/', 'billing-api']
    },
    [{ id: 'proj-1', machine: 'local', rootPath: '/home/dev/work/Assembly' }],
    'local'
  );

  assert.deepEqual(fromDirectories, [
    {
      name: 'Assembly',
      path: '/home/dev/work/Assembly',
      isGit: false,
      alreadyAddedProjectId: 'proj-1',
      branch: null
    },
    {
      name: 'billing-api',
      path: '/home/dev/work/billing-api',
      isGit: false,
      alreadyAddedProjectId: null,
      branch: null
    }
  ]);

  const fromEntries = normalizeFolderListingEntries(
    {
      path: '/home/dev/work',
      directories: ['/home/dev/work/ignored'],
      entries: [
        {
          name: 'Assembly',
          path: '/home/dev/work/Assembly',
          isGit: true,
          alreadyAddedProjectId: 'proj-99'
        }
      ]
    },
    [],
    'workbox-test'
  );

  assert.deepEqual(fromEntries, [
    {
      name: 'Assembly',
      path: '/home/dev/work/Assembly',
      isGit: true,
      alreadyAddedProjectId: 'proj-99',
      branch: null
    }
  ]);
});

test('evaluateParentRepoGuard blocks inside git repos and linked worktrees with parent recovery', () => {
  assert.deepEqual(evaluateParentRepoGuard(null, '/Users/jesse/dev/work'), { blocked: false });

  assert.deepEqual(
    evaluateParentRepoGuard(
      {
        inspection: {
          rootPath: '/Users/jesse/dev/work',
          title: 'work',
          repoKey: null,
          isGit: false,
          commonDir: null,
          unborn: false
        },
        existingProject: null,
        isLinkedWorktree: false,
        mainCheckoutPath: null
      },
      '/Users/jesse/dev/work'
    ),
    { blocked: false }
  );

  // Nested subdirectory inside an existing repo resolves to repoRoot and parent OUTSIDE the repo.
  assert.deepEqual(
    evaluateParentRepoGuard(
      {
        inspection: {
          rootPath: '/Users/jesse/dev/work/Assembly',
          title: 'Assembly',
          repoKey: 'https://github.com/jcoble/Assembly',
          isGit: true,
          commonDir: '/Users/jesse/dev/work/Assembly/.git',
          unborn: false
        },
        existingProject: null,
        isLinkedWorktree: false,
        mainCheckoutPath: null
      },
      '/Users/jesse/dev/work/Assembly/web/src'
    ),
    {
      blocked: true,
      repoRoot: '/Users/jesse/dev/work/Assembly',
      repoName: 'Assembly',
      suggestedParent: '/Users/jesse/dev/work',
      isLinkedWorktree: false,
      mainCheckoutPath: null
    }
  );

  // Linked worktree also blocks creation and exposes main checkout metadata.
  const linked = evaluateParentRepoGuard(
    {
      inspection: {
        rootPath: '/home/dev/worktrees/Assembly/lane-1',
        title: 'lane-1',
        repoKey: 'https://github.com/jcoble/Assembly',
        isGit: true,
        commonDir: '/home/dev/Assembly/.git',
        unborn: false
      },
      existingProject: null,
      isLinkedWorktree: true,
      mainCheckoutPath: '/home/dev/Assembly'
    },
    '/home/dev/worktrees/Assembly/lane-1'
  );
  assert.equal(linked.blocked, true);
  if (linked.blocked) {
    assert.equal(linked.isLinkedWorktree, true);
    assert.equal(linked.mainCheckoutPath, '/home/dev/Assembly');
    assert.equal(linked.suggestedParent, '/home/dev/worktrees/Assembly');
  }
});

test('title inference, folder slugging, and validation handle URLs, paths, spaces, and invalid separators', () => {
  assert.equal(suggestProjectTitleFromPath('/Users/jesse/dev/work/billing-api/'), 'billing-api');
  assert.equal(suggestProjectTitleFromUrl('https://github.com/jcoble/Assembly.git'), 'Assembly');
  assert.equal(suggestProjectTitleFromUrl('git@github.com:jcoble/billing-api.git/'), 'billing-api');

  assert.equal(sanitizeProjectFolderSlug('billing-service'), 'billing-service');
  assert.equal(sanitizeProjectFolderSlug('Assembly'), 'Assembly');
  assert.equal(sanitizeProjectFolderSlug('Billing API Service'), 'billing-api-service');

  assert.equal(validateProjectFolderName('billing-api'), null);
  assert.ok(validateProjectFolderName('nested/name'));
  assert.ok(validateProjectFolderName('..'));
});
