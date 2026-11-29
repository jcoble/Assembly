import assert from 'node:assert/strict';
import test from 'node:test';

import type { DiskUsageEntry, DiskUsageReport } from './resourceDiskTypes.ts';
import {
  buildReclaimRequest,
  diskEntryIsReclaimable,
  shapeDiskReport
} from './resourceDiskViewModel.ts';
import { buildStopRequest, stopTargetPids } from './resourceStopModel.ts';
import { reclaimableBytes } from './workspaceSpaceViewModel.ts';

test('stopTargetPids deduplicates PIDs, preserves root first, and drops invalid numbers', () => {
  const target = {
    scope: 'session' as const,
    label: 'Session',
    ownedId: 'owned-1',
    rootPid: 4200,
    pids: [4201, 4200, -5, 0, 4202.5, Number.NaN, 4203, 4201]
  };
  assert.deepEqual(stopTargetPids(target), [4200, 4201, 4203]);
  assert.deepEqual(buildStopRequest(target), {
    rootPid: 4200,
    ownedId: 'owned-1',
    expectedPids: [4200, 4201, 4203]
  });
});

test('disk reclaim refuses protected categories even if backend marks entry reclaimable', () => {
  const entries: DiskUsageEntry[] = [
    {
      id: 'e1',
      label: '.git',
      path: '/repo/.git',
      category: 'git-directory',
      categoryLabel: 'Git history',
      bytes: 800_000,
      reclaimable: true,
      truncated: false
    },
    {
      id: 'e2',
      label: 'worktree-a',
      path: '/repo/worktree-a',
      category: 'worktree',
      categoryLabel: 'Worktree',
      bytes: 500_000,
      reclaimable: true,
      truncated: false
    },
    {
      id: 'e3',
      label: 'transcripts',
      path: '/repo/transcripts',
      category: 'transcript-store',
      categoryLabel: 'Transcripts',
      bytes: 300_000,
      reclaimable: true,
      truncated: false
    },
    {
      id: 'e4',
      label: 'target',
      path: '/repo/target',
      category: 'cargo-target',
      categoryLabel: 'Cargo target',
      bytes: 2_000_000,
      reclaimable: true,
      truncated: false
    }
  ];

  for (const protectedEntry of entries.slice(0, 3)) {
    assert.equal(diskEntryIsReclaimable(protectedEntry), false);
    assert.equal(buildReclaimRequest(protectedEntry), null);
  }
  assert.equal(diskEntryIsReclaimable(entries[3]), true);
  assert.deepEqual(buildReclaimRequest(entries[3]), {
    path: '/repo/target',
    category: 'cargo-target',
    expectedBytes: 2_000_000
  });

  const report: DiskUsageReport = {
    generatedAtMs: 1_000,
    totalBytes: 3_600_000,
    sections: [
      {
        id: 'repo',
        label: 'Repo',
        root: '/repo',
        bytes: 3_600_000,
        measuredAtMs: 1_000,
        entries
      }
    ]
  };
  const shaped = shapeDiskReport(report);
  assert.equal(shaped.reclaimableBytes, 2_000_000);
});

test('workspace reclaimableBytes zeroes protected entries and clamps oversized safe candidates', () => {
  assert.equal(
    reclaimableBytes({ bytes: 1000, reclaimableBytes: 800, protection: 'dirty' }),
    0
  );
  assert.equal(
    reclaimableBytes({ bytes: 1000, reclaimableBytes: 800, protection: 'unmerged' }),
    0
  );
  assert.equal(
    reclaimableBytes({ bytes: 1000, reclaimableBytes: 800, protection: 'active' }),
    0
  );
  assert.equal(
    reclaimableBytes({ bytes: 1000, reclaimableBytes: 1500, protection: 'safe-candidate' }),
    1000
  );
  assert.equal(
    reclaimableBytes({ bytes: 1000, reclaimableBytes: -20, protection: 'safe-candidate' }),
    0
  );
});
