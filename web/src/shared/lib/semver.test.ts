import assert from 'node:assert/strict';
import { test } from 'node:test';
import { compareSemver, isVersionNewer, parseSemver } from './semver.ts';

test('parseSemver handles optional v prefix, two-part/three-part cores, prereleases, and build metadata', () => {
  assert.deepEqual(parseSemver('v2.1.10'), { core: [2, 1, 10], prerelease: [] });
  assert.deepEqual(parseSemver('V1.4'), { core: [1, 4, 0], prerelease: [] });
  assert.deepEqual(parseSemver('1.2.3-rc.2+build.45'), { core: [1, 2, 3], prerelease: ['rc', '2'] });
  assert.equal(parseSemver(''), null);
  assert.equal(parseSemver('latest'), null);
  assert.equal(parseSemver('1.2.3-'), null);
});

test('isVersionNewer uses strict > precedence so newer installed CLI is never flagged outdated', () => {
  assert.equal(isVersionNewer('2.1.10', '2.1.2'), true);
  assert.equal(isVersionNewer('v2.2.0', '2.1.99'), true);
  assert.equal(isVersionNewer('2.1.2', '2.1.2'), false);
  assert.equal(isVersionNewer('v2.1.2+abc', '2.1.2+xyz'), false);
  assert.equal(isVersionNewer('2.1.2', '2.2.0'), false);
  assert.equal(isVersionNewer('2.4.9', 'v2.5.0'), false);
  assert.equal(isVersionNewer('invalid', '1.0.0'), false);
  assert.equal(isVersionNewer('1.0.0', null), false);
});

test('compareSemver follows SemVer 2.0.0 prerelease ordering', () => {
  assert.equal(compareSemver('2.0.0', '2.0.0-rc.1'), 1);
  assert.equal(compareSemver('2.0.0-rc.1', '2.0.0'), -1);
  assert.equal(compareSemver('2.0.0-beta.10', '2.0.0-beta.2'), 1);
  assert.equal(compareSemver('2.0.0-alpha', '2.0.0-1'), 1);
  assert.equal(compareSemver('2.0.0-alpha.1', '2.0.0-alpha'), 1);
  assert.equal(compareSemver('2.0.0-rc.1', '2.0.0-rc.1+sha.123'), 0);
});
