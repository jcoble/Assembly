import assert from 'node:assert/strict';
import test from 'node:test';
import {
  buildProjectActionFromDraft,
  projectActionProcessesFor,
  type ProjectActionProcess
} from './projectActionDefinitions.ts';
import {
  resolveProjectActionContextMachine,
  resolveProjectActionDefinitionMachine
} from './projectActionMachine.ts';

test('Kind 2: local inspected target does not inherit remote selected session machine', () => {
  const localFolderTarget = { kind: 'folder-view', machine: 'local', folder: '/Users/dev/app' };
  const remoteSession = { machine: 'workbox-test' };

  assert.equal(resolveProjectActionContextMachine(localFolderTarget, remoteSession), null);
  assert.equal(resolveProjectActionContextMachine({ machine: '' }, remoteSession), null);
  assert.equal(resolveProjectActionContextMachine({ machine: null }, remoteSession), null);

  // Remote inspected target keeps its own machine.
  assert.equal(
    resolveProjectActionContextMachine({ machine: 'workbox-test' }, { machine: null }),
    'workbox-test'
  );

  // Only when target is absent does context fall back to the selected session's machine.
  assert.equal(resolveProjectActionContextMachine(null, remoteSession), 'workbox-test');
  assert.equal(resolveProjectActionContextMachine(undefined, { machine: 'local' }), null);
});

test('Kind 2: saved local action stays local even when a remote workspace shares the same path', () => {
  const localAction = buildProjectActionFromDraft('stack-local', {
    name: 'Local API',
    script: 'python3 -m http.server 8000',
    cwd: '/tmp/shared-workspace'
  });
  const remoteAction = buildProjectActionFromDraft('stack-remote', {
    name: 'Remote API',
    script: 'python3 -m http.server 8000',
    cwd: '/tmp/shared-workspace',
    machine: 'workbox-test'
  });

  // Saved local actions omit `machine` and always resolve to local (null), never inheriting a remote host.
  assert.equal(localAction.machine, undefined);
  assert.equal(resolveProjectActionDefinitionMachine(localAction), null);
  assert.equal(resolveProjectActionDefinitionMachine({ machine: 'local' }), null);
  assert.equal(resolveProjectActionDefinitionMachine({ machine: null }), null);

  // Saved remote actions stay pinned to their saved remote host.
  assert.equal(remoteAction.machine, 'workbox-test');
  assert.equal(resolveProjectActionDefinitionMachine(remoteAction), 'workbox-test');

  // Matching discovered processes stays aligned with each definition's own machine identity.
  const processes: ProjectActionProcess[] = [
    { pid: 101, port: 8000, command: 'python3', cwd: '/tmp/shared-workspace', machine: null },
    { pid: 202, port: 8000, command: 'python3', cwd: '/tmp/shared-workspace', machine: 'workbox-test' }
  ];
  assert.deepEqual(
    projectActionProcessesFor(localAction, processes).map((p) => p.pid),
    [101]
  );
  assert.deepEqual(
    projectActionProcessesFor(remoteAction, processes).map((p) => p.pid),
    [202]
  );
});
