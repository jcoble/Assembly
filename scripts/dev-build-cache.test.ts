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
  mkdirSync(join(root, 'web/build'), { recursive: true });
  writeFileSync(join(root, 'desktop/Cargo.toml'), '[package]\nname = "assembly-desktop"\nversion = "0.1.48"\n');
  writeFileSync(join(root, 'desktop/src/main.rs'), 'fn main() {}\n');
  writeFileSync(join(root, 'web/build/index.html'), '<html>v1</html>\n');
  writeFileSync(join(root, '.gitignore'), 'web/build/\ndesktop/target/\n');
  execFileSync('git', ['init', '-q', '-b', 'main'], { cwd: root });
  execFileSync('git', ['add', 'desktop/Cargo.toml', 'desktop/src/main.rs', '.gitignore'], { cwd: root });
  execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-qm', 'base'], { cwd: root });
  return Promise.resolve().then(() => run(root)).finally(() => rmSync(root, { recursive: true, force: true }));
}

test('desktop cache key changes on desktop dirty/untracked edits, profile switch, and web/build under release', () => withRepo(async root => {
  const debugBase = await buildInputIdentity(root, 'desktop', { profile: 'debug' });
  const releaseBase = await buildInputIdentity(root, 'desktop', { profile: 'release' });
  assert.notEqual(debugBase, releaseBase, 'debug and release profiles must have distinct cache keys');

  // Changing gitignored web/build must invalidate release key but leave debug key unchanged.
  writeFileSync(join(root, 'web/build/index.html'), '<html>v2</html>\n');
  assert.equal(await buildInputIdentity(root, 'desktop', { profile: 'debug' }), debugBase);
  const releaseWebChanged = await buildInputIdentity(root, 'desktop', { profile: 'release' });
  assert.notEqual(releaseWebChanged, releaseBase, 'web/build edit must invalidate --release cache key');

  // Dirty tracked desktop edit changes both debug and release keys.
  writeFileSync(join(root, 'desktop/src/main.rs'), 'fn main() { println!("hi"); }\n');
  const debugDirty = await buildInputIdentity(root, 'desktop', { profile: 'debug' });
  const releaseDirty = await buildInputIdentity(root, 'desktop', { profile: 'release' });
  assert.notEqual(debugDirty, debugBase);
  assert.notEqual(releaseDirty, releaseWebChanged);

  // Untracked desktop file also invalidates the cache key.
  writeFileSync(join(root, 'desktop/src/extra.rs'), 'pub const X: u8 = 1;\n');
  const debugUntracked = await buildInputIdentity(root, 'desktop', { profile: 'debug' });
  assert.notEqual(debugUntracked, debugDirty);

  // Missing web/build under release must fail explicitly instead of silently hashing empty.
  rmSync(join(root, 'web/build'), { recursive: true, force: true });
  await assert.rejects(() => buildInputIdentity(root, 'desktop', { profile: 'release' }), /embedded web build directory is missing/);
}));

test('ensureDesktopBinary caches atomically, restores across lanes without hardlinking, and rebuilds on web/build edit', () => withRepo(async root => {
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

  // Second check on same lane output is unchanged without rebuilding.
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

  // Editing web/build under --release must miss the cache and rebuild instead of restoring stale embedded UI.
  writeFileSync(join(root, 'web/build/app.js'), 'console.log("updated");\n');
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
