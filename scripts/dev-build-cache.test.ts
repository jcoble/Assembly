import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { buildInputIdentity, ensureDesktopBinary } from './dev-build-cache.ts';

function withRepo(run: (root: string) => Promise<void> | void) {
  const root = mkdtempSync(join(tmpdir(), 'assembly-build-cache-test-'));
  mkdirSync(join(root, 'desktop/src'), { recursive: true });
  mkdirSync(join(root, 'web/src'), { recursive: true });
  mkdirSync(join(root, 'web/build/_app'), { recursive: true });
  writeFileSync(join(root, 'desktop/Cargo.toml'), '[package]\nname = "assembly-desktop"\nversion = "0.1.48"\n');
  writeFileSync(join(root, 'desktop/src/main.rs'), 'fn main() {}\n');
  writeFileSync(join(root, 'web/src/app.ts'), 'export const version = 1;\n');
  writeFileSync(join(root, 'web/build/_app/version.json'), '{"version":"1000"}\n');
  writeFileSync(join(root, '.gitignore'), 'web/build/\nweb/.svelte-kit/\nweb/.vite/\nweb/node_modules/\ndesktop/target/\n');
  execFileSync('git', ['init', '-q', '-b', 'main'], { cwd: root });
  execFileSync('git', ['add', 'desktop/Cargo.toml', 'desktop/src/main.rs', 'web/src/app.ts', '.gitignore'], { cwd: root });
  execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-qm', 'base'], { cwd: root });
  return Promise.resolve().then(() => run(root)).finally(() => rmSync(root, { recursive: true, force: true }));
}

test('desktop cache key changes on desktop/web dirty or untracked edits and ignores web/build timestamp churn', () => withRepo(async root => {
  const debugBase = await buildInputIdentity(root, 'desktop', { profile: 'debug' });
  const releaseBase = await buildInputIdentity(root, 'desktop', { profile: 'release' });
  assert.notEqual(debugBase, releaseBase, 'debug and release profiles must have distinct cache keys');

  // Generated SvelteKit timestamp churn in web/build/_app/version.json must NOT invalidate --release cache key.
  writeFileSync(join(root, 'web/build/_app/version.json'), '{"version":"9999999999"}\n');
  assert.equal(await buildInputIdentity(root, 'desktop', { profile: 'release' }), releaseBase);
  assert.equal(await buildInputIdentity(root, 'desktop', { profile: 'debug' }), debugBase);

  // Dirty tracked web/ source edit must invalidate --release key while leaving debug key unchanged.
  writeFileSync(join(root, 'web/src/app.ts'), 'export const version = 2;\n');
  assert.equal(await buildInputIdentity(root, 'desktop', { profile: 'debug' }), debugBase);
  const releaseWebDirty = await buildInputIdentity(root, 'desktop', { profile: 'release' });
  assert.notEqual(releaseWebDirty, releaseBase, 'tracked web/ source edit must invalidate --release cache key');

  // Untracked web/ source file must also invalidate --release key while leaving debug key unchanged.
  writeFileSync(join(root, 'web/src/extra.ts'), 'export const extra = true;\n');
  assert.equal(await buildInputIdentity(root, 'desktop', { profile: 'debug' }), debugBase);
  const releaseWebUntracked = await buildInputIdentity(root, 'desktop', { profile: 'release' });
  assert.notEqual(releaseWebUntracked, releaseWebDirty, 'untracked web/ source file must invalidate --release cache key');

  // Dirty tracked desktop edit changes both debug and release keys.
  writeFileSync(join(root, 'desktop/src/main.rs'), 'fn main() { println!("hi"); }\n');
  const debugDirty = await buildInputIdentity(root, 'desktop', { profile: 'debug' });
  const releaseDirty = await buildInputIdentity(root, 'desktop', { profile: 'release' });
  assert.notEqual(debugDirty, debugBase);
  assert.notEqual(releaseDirty, releaseWebUntracked);

  // Untracked desktop file also invalidates the cache key.
  writeFileSync(join(root, 'desktop/src/extra.rs'), 'pub const X: u8 = 1;\n');
  const debugUntracked = await buildInputIdentity(root, 'desktop', { profile: 'debug' });
  assert.notEqual(debugUntracked, debugDirty);
}));

test('ensureDesktopBinary caches atomically, restores across lanes despite web/build churn, and rebuilds on web/ source edit', () => withRepo(async root => {
  const cacheDir = join(root, 'shared-cache');
  const lane1Bin = join(root, 'lane1/target/release/assembly-desktop');
  const lane2Bin = join(root, 'lane2/target/release/assembly-desktop');
  let builds = 0;

  const first = await ensureDesktopBinary({
    root,
    output: lane1Bin,
    profile: 'release',
    cacheDir,
    build: async () => {
      builds++;
      mkdirSync(join(root, 'lane1/target/release'), { recursive: true });
      writeFileSync(lane1Bin, 'release-binary-v1', { mode: 0o755 });
    },
  });
  assert.equal(first.status, 'built');
  assert.equal(builds, 1);
  assert.equal(readFileSync(first.cachePath, 'utf8'), 'release-binary-v1');

  // Simulated SvelteKit version.json timestamp churn does NOT cause a rebuild or cache miss.
  writeFileSync(join(root, 'web/build/_app/version.json'), '{"version":"2000"}\n');
  const second = await ensureDesktopBinary({
    root,
    output: lane1Bin,
    profile: 'release',
    cacheDir,
    build: async () => { builds++; },
  });
  assert.equal(second.status, 'unchanged');
  assert.equal(builds, 1);

  // Restoring into a second lane target hits the shared cache without calling build() and copies with a distinct inode.
  const restored = await ensureDesktopBinary({
    root,
    output: lane2Bin,
    profile: 'release',
    cacheDir,
    build: async () => { builds++; },
  });
  assert.equal(restored.status, 'cached');
  assert.equal(restored.key, first.key);
  assert.equal(builds, 1);
  assert.equal(readFileSync(lane2Bin, 'utf8'), 'release-binary-v1');
  assert.notEqual(statSync(lane2Bin).ino, statSync(restored.cachePath).ino, 'cached restore must copy, never raw hardlink');

  // Mutating lane2's binary must never corrupt the shared cache entry.
  writeFileSync(lane2Bin, 'mutated-in-lane2');
  assert.equal(readFileSync(restored.cachePath, 'utf8'), 'release-binary-v1');

  // Editing a web/ source file under --release must miss the cache and rebuild instead of restoring stale embedded UI.
  writeFileSync(join(root, 'web/src/app.ts'), 'export const version = 2;\n');
  const rebuilt = await ensureDesktopBinary({
    root,
    output: lane1Bin,
    profile: 'release',
    cacheDir,
    build: async () => {
      builds++;
      writeFileSync(lane1Bin, 'release-binary-v2', { mode: 0o755 });
    },
  });
  assert.equal(rebuilt.status, 'built');
  assert.notEqual(rebuilt.key, first.key);
  assert.equal(builds, 2);
  assert.equal(readFileSync(rebuilt.cachePath, 'utf8'), 'release-binary-v2');
}));

test('ensureDesktopBinary writes its receipt under its own target dir without clobbering app:dev receipt', () => withRepo(async root => {
  const appDevReceipt = join(root, 'desktop/target/dev-desktop-build.json');
  mkdirSync(join(root, 'desktop/target'), { recursive: true });
  writeFileSync(appDevReceipt, '{"key":"app-dev-sentinel","outputs":[]}');

  const cacheDir = join(root, 'shared-cache');
  const laneBin = join(root, 'lane-data/target/debug/assembly-desktop');
  const res = await ensureDesktopBinary({
    root,
    output: laneBin,
    profile: 'debug',
    cacheDir,
    build: async () => {
      mkdirSync(join(root, 'lane-data/target/debug'), { recursive: true });
      writeFileSync(laneBin, 'lane-debug-bin', { mode: 0o755 });
    },
  });
  assert.equal(res.status, 'built');
  assert.equal(readFileSync(appDevReceipt, 'utf8'), '{"key":"app-dev-sentinel","outputs":[]}');
  const laneReceipt = JSON.parse(readFileSync(join(root, 'lane-data/target/dev-desktop-build.json'), 'utf8'));
  assert.equal(laneReceipt.key, res.key);
}));
