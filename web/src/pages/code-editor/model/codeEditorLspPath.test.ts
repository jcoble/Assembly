import assert from 'node:assert/strict';
import test from 'node:test';

import {
  normalizeLspPath,
  normalizeLspPreview,
  normalizeLspRoot,
  resolveLspMachine
} from './codeEditorLspPath.ts';
import type { SourcePreview } from './codeEditorTypes.ts';

test('normalizeLspRoot and normalizeLspPath unwrap assembly-remote:// URIs for .NET LSP RPCs', () => {
  assert.equal(
    normalizeLspRoot('assembly-remote://workbox-test/home/dev/Assembly'),
    '/home/dev/Assembly'
  );
  assert.equal(
    normalizeLspRoot('assembly-remote://workbox%20test/srv/app'),
    '/srv/app'
  );
  assert.equal(normalizeLspRoot('/Users/jesse/dev/Assembly'), '/Users/jesse/dev/Assembly');
  assert.equal(normalizeLspRoot('   '), null);
  assert.equal(normalizeLspRoot(null), null);

  assert.equal(
    normalizeLspPath('assembly-remote://workbox-test/home/dev/Assembly/web/src/App.svelte'),
    '/home/dev/Assembly/web/src/App.svelte'
  );
  assert.equal(normalizeLspPath('src/App.svelte'), 'src/App.svelte');
});

test('normalizeLspPreview strips remote URI prefixes from document paths without altering content', () => {
  const preview: SourcePreview = {
    path: 'assembly-remote://workbox-test/home/dev/Assembly/src/main.ts',
    relativePath: 'src/main.ts',
    fileName: 'main.ts',
    language: 'typescript',
    byteCount: 12,
    content: 'export {};\n',
    lineCount: 2,
    revision: 'rev-1'
  };
  const payload = normalizeLspPreview(preview);
  assert.equal(payload.path, '/home/dev/Assembly/src/main.ts');
  assert.equal(payload.relativePath, 'src/main.ts');
  assert.equal(payload.content, 'export {};\n');
});

test('resolveLspMachine prefers explicit remote target machine and falls back to URI machine', () => {
  assert.equal(
    resolveLspMachine('workbox-test', 'assembly-remote://other/repo'),
    'workbox-test'
  );
  assert.equal(
    resolveLspMachine('local', 'assembly-remote://workbox-test/home/dev/repo'),
    'workbox-test'
  );
  assert.equal(resolveLspMachine('local', '/local/repo'), undefined);
  assert.equal(resolveLspMachine(null, '/local/repo'), undefined);
});
