import { normalizeGitTaskID } from './gitTaskLinks';

export type GitCommitGraphKind = 'head' | 'branch' | 'merge' | 'root' | 'commit';

export type GitCommitOwnershipBadgeTone =
  | 'head'
  | 'upstream'
  | 'tag'
  | 'branch'
  | 'task'
  | 'merge'
  | 'root';

export type GitCommitOwnershipBadge = {
  label: string;
  title: string;
  tone: GitCommitOwnershipBadgeTone;
};

export type GitCommitOwnershipBadgeInput = {
  refs: string;
  taskID?: string | null;
  taskSource?: string | null;
  parentCount?: number | null;
};

export type GitGraphRefSummary = {
  labels: string[];
  headLabels: string[];
  branchLabels: string[];
  remoteLabels: string[];
  tagLabels: string[];
  label: string;
};

export function gitRefLabels(refs: string): string[] {
  return refs
    .split(',')
    .map((ref) => ref.trim())
    .filter(Boolean);
}

export function isRemoteRefLabel(label: string): boolean {
  if (!label || label === 'HEAD' || label.startsWith('HEAD ->') || label.startsWith('tag:')) {
    return false;
  }
  if (label.startsWith('refs/')) return false;
  return /^[A-Za-z0-9_.-]+\/.+/.test(label);
}

export function branchLabelFromRef(label: string): string | null {
  if (!label) return null;
  if (label.startsWith('HEAD ->')) return label.replace(/^HEAD ->\s*/, '').trim() || null;
  if (label === 'HEAD' || label.startsWith('tag:') || isRemoteRefLabel(label)) return null;
  return label;
}

export function gitCommitRefSummary(refs: string): GitGraphRefSummary {
  const labels = gitRefLabels(refs);
  const headLabels = labels.filter((label) => label === 'HEAD' || label.startsWith('HEAD ->'));
  const tagLabels = labels.filter((label) => label.startsWith('tag:'));
  const remoteLabels = labels.filter(isRemoteRefLabel);
  const branchLabels = labels
    .map(branchLabelFromRef)
    .filter((label): label is string => Boolean(label));

  return {
    labels,
    headLabels,
    branchLabels,
    remoteLabels,
    tagLabels,
    label: labels.length > 0 ? labels.join(', ') : 'no refs'
  };
}

export function gitCommitGraphKind(refs: string, _index: number, parentCount = 1): GitCommitGraphKind {
  const labels = gitRefLabels(refs);
  if (labels.some((label) => label === 'HEAD' || label.startsWith('HEAD ->'))) return 'head';
  if (parentCount > 1) return 'merge';
  if (labels.length > 0) return 'branch';
  if (parentCount === 0) return 'root';
  return 'commit';
}

export function gitCommitTopologyLabel(refs: string, index: number, parentCount = 1): string {
  const kind = gitCommitGraphKind(refs, index, parentCount);
  switch (kind) {
    case 'head':
      return 'HEAD';
    case 'branch':
      return 'REF';
    case 'merge':
      return 'MERGE';
    case 'root':
      return 'ROOT';
    case 'commit':
    default:
      return 'COMMIT';
  }
}

export function gitCommitOwnershipBadges(input: GitCommitOwnershipBadgeInput): GitCommitOwnershipBadge[] {
  const labels = gitRefLabels(input.refs);
  const badges: GitCommitOwnershipBadge[] = [];
  const headLabels = labels.filter((label) => label === 'HEAD' || label.startsWith('HEAD ->'));
  const upstreamLabels = labels.filter(isRemoteRefLabel);
  const tagLabels = labels.filter((label) => label.startsWith('tag:'));
  const branchLabels = labels.filter(
    (label) =>
      !headLabels.includes(label) && !upstreamLabels.includes(label) && !tagLabels.includes(label)
  );
  const normalizedTaskID = normalizeGitTaskID(input.taskID);
  const parentCount =
    typeof input.parentCount === 'number' && Number.isFinite(input.parentCount)
      ? Math.max(0, Math.floor(input.parentCount))
      : 1;

  if (headLabels.length > 0) {
    badges.push({ label: 'HEAD', title: headLabels.join(', '), tone: 'head' });
  }
  if (upstreamLabels.length > 0) {
    badges.push({ label: 'UPSTREAM', title: upstreamLabels.join(', '), tone: 'upstream' });
  }
  if (tagLabels.length > 0) {
    badges.push({ label: 'TAG', title: tagLabels.join(', '), tone: 'tag' });
  } else if (branchLabels.length > 0 && headLabels.length === 0) {
    badges.push({ label: 'BRANCH', title: branchLabels.join(', '), tone: 'branch' });
  }
  if (normalizedTaskID) {
    badges.push({
      label: normalizedTaskID,
      title:
        input.taskSource === 'refs'
          ? 'Task from branch/ref'
          : input.taskSource === 'subject'
            ? 'Task from subject'
            : 'Task from Git metadata',
      tone: 'task'
    });
  }
  if (parentCount > 1) {
    badges.push({ label: 'MERGE', title: `${parentCount} parents`, tone: 'merge' });
  } else if (parentCount === 0) {
    badges.push({ label: 'ROOT', title: 'Root commit', tone: 'root' });
  }
  return badges;
}
