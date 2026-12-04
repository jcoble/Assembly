import assert from 'node:assert/strict';
import test from 'node:test';
import {
  followModeAfterReturnToSession,
  isAgentCwdDrifted,
  normalizeAgentCwdChange,
  resolveTerminalTarget,
  resolveWorkspaceTarget,
  shouldShowExplicitTerminalBanner,
  type AgentCwdChange,
  type FolderViewTarget
} from '../../../entities/session/model/agentCwdTarget.ts';
import { createSessionOverrideInvalidator } from './sessionOverrideInvalidator.ts';

const baseSession = {
  id: 'sess-1',
  machine: 'local',
  projectId: 'proj-assembly',
  checkoutRoot: '/dev/work/Assembly',
  root: '/dev/work/Assembly',
  title: 'Unified projects'
};

const driftedAgentCwd: AgentCwdChange = {
  sessionId: 'sess-1',
  machine: 'local',
  sessionFolder: '/dev/work/Assembly',
  observedFolder: '/dev/work/worktrees/Assembly/tsk-1764',
  observedBranch: 'feat/unified-projects',
  observedRepoRoot: '/dev/work/Assembly',
  sameRepo: true,
  isWorktree: true,
  observedAt: '2026-12-04T15:00:00Z'
};

const explicitOverride: FolderViewTarget = {
  kind: 'folder-view',
  machine: 'local',
  projectId: 'proj-mcb',
  folder: '/dev/work/mac-command-bar'
};

test('resolveWorkspaceTarget enforces Explicit Override > Agent CWD Follow > Session Checkout > Project Root', () => {
  // 1. Explicit OpenAnotherProject override ALWAYS wins even when autoFollow + following are active.
  const pinned = resolveWorkspaceTarget({
    folderOverride: explicitOverride,
    session: baseSession,
    sessionBaseProjectRoot: '/dev/work/Assembly',
    agentCwd: driftedAgentCwd,
    followMode: 'following',
    autoFollow: true
  });
  assert.equal(pinned.source, 'explicit-override');
  assert.deepEqual(pinned.target, explicitOverride);

  // 2. Agent CWD Follow wins over session checkout when following or autoFollow is enabled.
  const following = resolveWorkspaceTarget({
    folderOverride: null,
    session: baseSession,
    sessionBaseProjectRoot: '/dev/work/Assembly',
    agentCwd: driftedAgentCwd,
    followMode: 'following',
    autoFollow: false
  });
  assert.equal(following.source, 'agent-follow');
  assert.deepEqual(following.target, {
    kind: 'folder-view',
    machine: 'local',
    projectId: 'proj-assembly',
    folder: '/dev/work/worktrees/Assembly/tsk-1764'
  });

  const autoFollowing = resolveWorkspaceTarget({
    folderOverride: null,
    session: baseSession,
    agentCwd: driftedAgentCwd,
    followMode: 'manual',
    autoFollow: true
  });
  assert.equal(autoFollowing.source, 'agent-follow');

  // Pausing or dismissing stops auto-follow and drops back to the session checkout.
  const paused = resolveWorkspaceTarget({
    folderOverride: null,
    session: baseSession,
    agentCwd: driftedAgentCwd,
    followMode: 'paused',
    autoFollow: true
  });
  assert.equal(paused.source, 'session-checkout');
  assert.equal(paused.target?.kind, 'session');

  // 3. Session active checkout when not following.
  const manual = resolveWorkspaceTarget({
    folderOverride: null,
    session: baseSession,
    agentCwd: driftedAgentCwd,
    followMode: 'manual',
    autoFollow: false
  });
  assert.equal(manual.source, 'session-checkout');
  assert.deepEqual(manual.target, {
    kind: 'session',
    machine: 'local',
    sessionId: 'sess-1',
    projectId: 'proj-assembly',
    checkoutRoot: '/dev/work/Assembly'
  });

  // 4. Session base project root fallback when session checkoutRoot/root are missing.
  const fallbackRoot = resolveWorkspaceTarget({
    folderOverride: null,
    session: { id: 'sess-2', machine: 'local', projectId: 'proj-assembly', checkoutRoot: null, root: null },
    sessionBaseProjectRoot: '/dev/work/Assembly',
    agentCwd: null,
    followMode: 'manual',
    autoFollow: false
  });
  assert.equal(fallbackRoot.source, 'project-root');
  assert.deepEqual(fallbackRoot.target, {
    kind: 'session',
    machine: 'local',
    sessionId: 'sess-2',
    projectId: 'proj-assembly',
    checkoutRoot: '/dev/work/Assembly'
  });
});

test('switching sessions clears explicit folder override and stops prior override from sticking', () => {
  let folderOverride: FolderViewTarget | null = explicitOverride;
  const invalidator = createSessionOverrideInvalidator('sess-1', () => {
    folderOverride = null;
  });

  assert.equal(invalidator.sync('sess-1'), false);
  assert.notEqual(folderOverride, null);

  assert.equal(invalidator.sync('sess-2'), true);
  assert.equal(folderOverride, null);

  const afterSwitch = resolveWorkspaceTarget({
    folderOverride,
    session: { ...baseSession, id: 'sess-2' },
    agentCwd: driftedAgentCwd, // belongs to sess-1, must not leak to sess-2
    followMode: 'following',
    autoFollow: true
  });
  assert.equal(afterSwitch.source, 'session-checkout');
  assert.equal(afterSwitch.target?.kind, 'session');
  if (afterSwitch.target?.kind === 'session') {
    assert.equal(afterSwitch.target.sessionId, 'sess-2');
  }
});

test('resolveTerminalTarget never auto-rekeys on agent CWD drift and supports explicit FolderView opt-in', () => {
  // Even when Files/Git follows agent CWD, Terminal keeps the session PTY untouched.
  const undisturbed = resolveTerminalTarget({
    folderOverride: null,
    explicitTerminalFolder: null,
    session: baseSession,
    sessionBaseProjectRoot: '/dev/work/Assembly'
  });
  assert.deepEqual(undisturbed, {
    kind: 'session',
    machine: 'local',
    sessionId: 'sess-1',
    projectId: 'proj-assembly',
    checkoutRoot: '/dev/work/Assembly'
  });

  // Explicit opt-in "Open shell in <agent-wt>" switches Terminal to FolderView.
  const optInShell: FolderViewTarget = {
    kind: 'folder-view',
    machine: 'workbox-test',
    projectId: 'proj-assembly',
    folder: '/home/dev/work/worktrees/Assembly/tsk-1764'
  };
  const openedOptIn = resolveTerminalTarget({
    folderOverride: null,
    explicitTerminalFolder: optInShell,
    session: baseSession
  });
  assert.deepEqual(openedOptIn, optInShell);

  // Explicit OpenAnotherProject override takes precedence over opt-in terminal folder.
  const pinnedTerminal = resolveTerminalTarget({
    folderOverride: explicitOverride,
    explicitTerminalFolder: optInShell,
    session: baseSession
  });
  assert.deepEqual(pinnedTerminal, explicitOverride);
});

test('normalizeAgentCwdChange clears when observedFolder is null and detects drift accurately', () => {
  assert.equal(
    normalizeAgentCwdChange('sess-1', { ...driftedAgentCwd, observedFolder: null }),
    null
  );
  assert.equal(isAgentCwdDrifted(driftedAgentCwd, '/dev/work/Assembly/'), true);
  assert.equal(
    isAgentCwdDrifted(driftedAgentCwd, '/dev/work/worktrees/Assembly/tsk-1764/'),
    false
  );
});

test('explicit opt-in terminal target and return banner persist after agent CWD drift clears', () => {
  const optInShell: FolderViewTarget = {
    kind: 'folder-view',
    machine: 'local',
    projectId: 'proj-assembly',
    folder: '/dev/work/worktrees/Assembly/tsk-1764'
  };

  // Agent returns to the session folder -> agentCwd clears to null, but explicit terminal stays pinned.
  const clearedAgentCwd = normalizeAgentCwdChange('sess-1', {
    ...driftedAgentCwd,
    observedFolder: null
  });
  assert.equal(clearedAgentCwd, null);

  assert.deepEqual(
    resolveTerminalTarget({
      folderOverride: null,
      explicitTerminalFolder: optInShell,
      session: baseSession
    }),
    optInShell
  );

  // Way back out: Terminal tab still shows the explicit-shell return banner when drift has cleared.
  assert.equal(
    shouldShowExplicitTerminalBanner({
      sessionId: 'sess-1',
      activeTab: 'terminal',
      folderOverride: null,
      explicitTerminalFolder: optInShell
    }),
    true
  );

  // Non-terminal tabs and explicit OpenAnotherProject overrides do not show the terminal return banner.
  assert.equal(
    shouldShowExplicitTerminalBanner({
      sessionId: 'sess-1',
      activeTab: 'source-control',
      folderOverride: null,
      explicitTerminalFolder: optInShell
    }),
    false
  );
  assert.equal(
    shouldShowExplicitTerminalBanner({
      sessionId: 'sess-1',
      activeTab: 'terminal',
      folderOverride: explicitOverride,
      explicitTerminalFolder: optInShell
    }),
    false
  );

  // Clicking "Return to session" clears explicitTerminalFolder and restores the session shell.
  assert.deepEqual(
    resolveTerminalTarget({
      folderOverride: null,
      explicitTerminalFolder: null,
      session: baseSession
    }),
    {
      kind: 'session',
      machine: 'local',
      sessionId: 'sess-1',
      projectId: 'proj-assembly',
      checkoutRoot: '/dev/work/Assembly'
    }
  );
});

test('returning to the session checkout while following an agent worktree pauses follow and restores session target', () => {
  for (const autoFollow of [false, true]) {
    const beforeReturn = resolveWorkspaceTarget({
      folderOverride: null,
      session: baseSession,
      agentCwd: driftedAgentCwd,
      followMode: 'following',
      autoFollow
    });
    assert.equal(beforeReturn.source, 'agent-follow');

    const modeAfterReturn = followModeAfterReturnToSession(autoFollow);
    const afterReturn = resolveWorkspaceTarget({
      folderOverride: null,
      session: baseSession,
      agentCwd: driftedAgentCwd,
      followMode: modeAfterReturn,
      autoFollow
    });
    assert.equal(afterReturn.source, 'session-checkout');
    assert.deepEqual(afterReturn.target, {
      kind: 'session',
      machine: 'local',
      sessionId: 'sess-1',
      projectId: 'proj-assembly',
      checkoutRoot: '/dev/work/Assembly'
    });
  }
});
