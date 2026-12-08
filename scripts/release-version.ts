// The one release version. It's set by hand in the source (desktop/Cargo.toml); a release only reads it.
// - Tag pushes (`refs/tags/assembly-v<ver>`) must match desktop/Cargo.toml and be strictly above published releases.
// - Main branch pushes (`refs/heads/main`) auto-release whenever desktop/Cargo.toml is above every published release,
//   and cleanly skip (should_release=false) when that version is already published.
// - Manual `workflow_dispatch` may run from main or any branch (e.g. jesse-test / PR branch) as long as
//   desktop/Cargo.toml is above every published release, with optional `remote_only=true` to build only the Linux remote.
import { execFileSync } from 'node:child_process';
import { appendFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { desktopVersion } from './desktop-release.ts';

const published = /^assembly-v(\d+)\.(\d+)\.(\d+)$/;

export type ReleasePlan =
  | { release: true; version: string; tag: string; buildDesktop: boolean }
  | { release: false; version: string; tag: string; buildDesktop: false; reason: string };

export function releaseVersion(ref: string, version: string): string {
  const expected = `refs/tags/assembly-v${version}`;
  if (ref !== expected) throw new Error(`Releases run only from the tag ${expected}, not ${ref || 'an unknown ref'}`);
  return version;
}

function isAbove(version: number[], other: number[]): boolean {
  const difference = version.map((part, index) => part - other[index]).find(part => part !== 0);
  return difference !== undefined && difference > 0;
}

function findBlockingPublishedTag(version: string, publishedTags: string[]): string | null {
  const parts = version.split('.').map(Number);
  for (const tag of publishedTags) {
    const match = published.exec(tag);
    if (match && !isAbove(parts, match.slice(1).map(Number))) return tag;
  }
  return null;
}

export function requireBump(version: string, publishedTags: string[]): void {
  const blocker = findBlockingPublishedTag(version, publishedTags);
  if (blocker) {
    throw new Error(`${version} is not above the published ${blocker}: bump the version in desktop/Cargo.toml first`);
  }
}

export function resolveReleasePlan(options: {
  eventName: string;
  ref: string;
  version: string;
  publishedTags: string[];
  remoteOnly?: boolean;
}): ReleasePlan {
  const { eventName, ref, version, publishedTags, remoteOnly = false } = options;
  const tag = `assembly-v${version}`;

  if (eventName === 'workflow_dispatch') {
    requireBump(version, publishedTags);
    return { release: true, version, tag, buildDesktop: !remoteOnly };
  }

  if (eventName === 'push' && ref === 'refs/heads/main') {
    const blocker = findBlockingPublishedTag(version, publishedTags);
    if (blocker) {
      return {
        release: false,
        version,
        tag,
        buildDesktop: false,
        reason: `${version} is not above published ${blocker}; skipping automatic main release`,
      };
    }
    return { release: true, version, tag, buildDesktop: true };
  }

  releaseVersion(ref, version);
  requireBump(version, publishedTags);
  return { release: true, version, tag, buildDesktop: true };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const version = desktopVersion();
  const releases = execFileSync(
    'gh',
    ['api', '--paginate', `repos/${process.env.GITHUB_REPOSITORY}/releases`, '--jq', '.[] | select(.draft | not) | .tag_name'],
    { encoding: 'utf8' },
  );
  const plan = resolveReleasePlan({
    eventName: process.env.GITHUB_EVENT_NAME ?? 'push',
    ref: process.env.GITHUB_REF ?? '',
    version,
    publishedTags: releases.split('\n').filter(Boolean),
    remoteOnly: process.env.REMOTE_ONLY === 'true',
  });
  if (!process.env.GITHUB_OUTPUT) throw new Error('GITHUB_OUTPUT is required');
  if (!plan.release) console.log(plan.reason);
  appendFileSync(
    process.env.GITHUB_OUTPUT,
    `should_release=${plan.release}\nversion=${plan.version}\ntag=${plan.tag}\nbuild_desktop=${plan.buildDesktop}\n`,
  );
}
