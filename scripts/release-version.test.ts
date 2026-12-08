import assert from 'node:assert/strict';
import { test } from 'node:test';
import { releaseVersion, requireBump, resolveReleasePlan } from './release-version.ts';

test('the tag naming the declared version releases it', () => {
  assert.equal(releaseVersion('refs/tags/assembly-v1.2.3', '1.2.3'), '1.2.3');
});

test('a tag naming any other version is refused', () => {
  assert.throws(() => releaseVersion('refs/tags/assembly-v1.2.4', '1.2.3'), /only from the tag refs\/tags\/assembly-v1\.2\.3/);
});

test('a branch, including main, never releases', () => {
  assert.throws(() => releaseVersion('refs/heads/main', '1.2.3'), /only from the tag/);
  assert.throws(() => releaseVersion('', '1.2.3'), /only from the tag/);
});

test('a version above every published release may release, whatever else is published', () => {
  requireBump('1.2.4', ['assembly-v1.2.3', 'assembly-v1.1.9', 'assembly-providers-41673229351-1']);
  requireBump('1.10.0', ['assembly-v1.9.9']);
  requireBump('0.1.0', []);
});

test('a release with no bump since the last one is refused', () => {
  assert.throws(() => requireBump('1.2.3', ['assembly-v1.2.3']), /not above the published assembly-v1\.2\.3: bump/);
});

test('a version below a published release is refused', () => {
  assert.throws(() => requireBump('1.2.3', ['assembly-v1.10.0']), /not above the published assembly-v1\.10\.0/);
});

test('push to main auto-releases when desktop/Cargo.toml is above all published releases', () => {
  assert.deepEqual(
    resolveReleasePlan({
      eventName: 'push',
      ref: 'refs/heads/main',
      version: '0.1.75',
      publishedTags: ['assembly-v0.1.74', 'assembly-providers-1-1'],
    }),
    { release: true, version: '0.1.75', tag: 'assembly-v0.1.75', buildDesktop: true },
  );
});

test('push to main cleanly skips when desktop/Cargo.toml is already published', () => {
  const plan = resolveReleasePlan({
    eventName: 'push',
    ref: 'refs/heads/main',
    version: '0.1.74',
    publishedTags: ['assembly-v0.1.74'],
  });
  assert.equal(plan.release, false);
  assert.equal(plan.tag, 'assembly-v0.1.74');
  assert.equal(plan.buildDesktop, false);
});

test('workflow_dispatch releases from main or a test branch and supports remoteOnly', () => {
  assert.deepEqual(
    resolveReleasePlan({
      eventName: 'workflow_dispatch',
      ref: 'refs/heads/jesse-test',
      version: '0.1.75',
      publishedTags: ['assembly-v0.1.74'],
      remoteOnly: false,
    }),
    { release: true, version: '0.1.75', tag: 'assembly-v0.1.75', buildDesktop: true },
  );
  assert.deepEqual(
    resolveReleasePlan({
      eventName: 'workflow_dispatch',
      ref: 'refs/heads/jesse-test',
      version: '0.1.75',
      publishedTags: ['assembly-v0.1.74'],
      remoteOnly: true,
    }),
    { release: true, version: '0.1.75', tag: 'assembly-v0.1.75', buildDesktop: false },
  );
  assert.throws(
    () => resolveReleasePlan({
      eventName: 'workflow_dispatch',
      ref: 'refs/heads/jesse-test',
      version: '0.1.74',
      publishedTags: ['assembly-v0.1.74'],
    }),
    /not above the published assembly-v0\.1\.74/,
  );
});

test('push to a non-main branch never releases', () => {
  assert.throws(
    () => resolveReleasePlan({
      eventName: 'push',
      ref: 'refs/heads/feature-x',
      version: '0.1.75',
      publishedTags: ['assembly-v0.1.74'],
    }),
    /only from the tag/,
  );
});
