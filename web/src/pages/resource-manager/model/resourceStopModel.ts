/**
 * resourceStopModel.ts — the words and the request behind the stop button.
 */

export type ResourceStopScope = 'session' | 'process';

export type ResourceStopTarget = {
  scope: ResourceStopScope;
  label: string;
  ownedId?: string;
  rootPid: number;
  pids: number[];
};

export type ResourceStopQuestion = {
  title: string;
  intro: string;
  lines: string[];
  confirmLabel: string;
  cancelLabel: string;
};

export type ResourceStopRequestBody = {
  rootPid: number;
  ownedId?: string;
  expectedPids: number[];
};

export function stopTargetPids(target: ResourceStopTarget): number[] {
  const seen = new Set<number>();
  const ordered: number[] = [];
  for (const pid of [target.rootPid, ...target.pids]) {
    if (!Number.isInteger(pid) || pid <= 0 || seen.has(pid)) continue;
    seen.add(pid);
    ordered.push(pid);
  }
  return ordered;
}

function joinPids(pids: number[]): string {
  if (pids.length === 0) return 'none';
  if (pids.length === 1) return `PID ${pids[0]}`;
  return `PIDs ${pids.slice(0, -1).join(', ')} and ${pids[pids.length - 1]}`;
}

export function describeStopQuestion(target: ResourceStopTarget): ResourceStopQuestion {
  const pids = stopTargetPids(target);
  const isSession = target.scope === 'session';
  return {
    title: `Stop ${target.label}?`,
    intro: isSession
      ? 'This ends the session and everything running under it.'
      : 'This ends this process and anything it started.',
    lines: [
      `${pids.length} ${pids.length === 1 ? 'process' : 'processes'} will be asked to stop: ${joinPids(pids)}.`,
      'Anything still running five seconds later is forced to quit.',
      'Unsaved work in those processes is lost.'
    ],
    confirmLabel: pids.length === 1 ? 'Stop process' : 'Stop processes',
    cancelLabel: 'Leave it running'
  };
}

export function buildStopRequest(target: ResourceStopTarget): ResourceStopRequestBody {
  const request: ResourceStopRequestBody = {
    rootPid: target.rootPid,
    expectedPids: stopTargetPids(target)
  };
  if (target.ownedId) request.ownedId = target.ownedId;
  return request;
}
