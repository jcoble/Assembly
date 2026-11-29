import {
  invalidateExpectedSourceIfStale,
  resolveExpectedSourceForProject,
  resolveExpectedSourceForTarget
} from '@/entities/git-repository';
import {
  fetchPullRequestDetail,
  fetchPullRequestFile,
  launchGitOperation,
  type GitOperationAction,
  type GitOperationHandle,
  type PrFileContextDto,
  type PullRequestDetailDto
} from '@/shared/api';
import { workbenchTargetSessionField, type WorkbenchTarget } from '@/shared/routing';

export interface PullRequestOwnerProject {
  id: string;
  machine: string;
  rootPath: string;
}

export async function readPullRequestDetailForOwner(args: {
  repository: string;
  number: number;
  project: PullRequestOwnerProject | null;
  target: WorkbenchTarget | null;
  signal: AbortSignal;
}): Promise<PullRequestDetailDto> {
  const ownerMachine = args.project?.machine ?? args.target?.machine ?? null;
  const session = args.project
    ? null
    : args.target
      ? workbenchTargetSessionField(args.target)
      : null;
  try {
    const expectedSource = args.project
      ? await resolveExpectedSourceForProject(args.project.machine, args.signal)
      : await resolveExpectedSourceForTarget(args.target, args.signal);
    return await fetchPullRequestDetail(
      {
        session,
        projectId: args.project?.id ?? null,
        number: args.number,
        expectedSource
      },
      { signal: args.signal, key: `git:pr:${args.repository}:${args.number}` }
    );
  } catch (reason) {
    invalidateExpectedSourceIfStale(reason, ownerMachine);
    throw reason;
  }
}

export async function readPullRequestFileForOwner(args: {
  pr: PullRequestDetailDto;
  path: string;
  project: PullRequestOwnerProject | null;
  target: WorkbenchTarget | null;
  signal: AbortSignal;
}): Promise<PrFileContextDto> {
  const ownerMachine = args.project?.machine ?? args.target?.machine ?? null;
  const session = args.project
    ? null
    : args.target
      ? workbenchTargetSessionField(args.target)
      : null;
  try {
    const expectedSource = args.project
      ? await resolveExpectedSourceForProject(args.project.machine, args.signal)
      : await resolveExpectedSourceForTarget(args.target, args.signal);
    return await fetchPullRequestFile(
      {
        session,
        projectId: args.project?.id ?? null,
        number: args.pr.number,
        path: args.path,
        baseSha: args.pr.baseSha,
        headSha: args.pr.headSha,
        expectedSource
      },
      { signal: args.signal, key: `git:prFile:${args.pr.repository}:${args.pr.number}:${args.path}` }
    );
  } catch (reason) {
    invalidateExpectedSourceIfStale(reason, ownerMachine);
    throw reason;
  }
}

export interface PullRequestOpCallbacks {
  onSucceeded: (result: unknown) => void;
  onFailed: (message: string, uncertain: boolean) => void;
}

export interface PullRequestOpContext {
  pr: PullRequestDetailDto;
  target: WorkbenchTarget | null;
  project: PullRequestOwnerProject | null;
  isCurrent: () => boolean;
}

export function launchPullRequestAction(
  action: Extract<GitOperationAction, 'comment' | 'reply' | 'review' | 'merge' | 'draftReview'>,
  ctx: PullRequestOpContext,
  args: Record<string, unknown>,
  callbacks: PullRequestOpCallbacks
): { dispose: () => void } {
  let disposed = false;
  let handle: GitOperationHandle | null = null;
  const project = ctx.project;
  const session = project
    ? null
    : ctx.target
      ? workbenchTargetSessionField(ctx.target)
      : null;
  const ownerMachine = project?.machine ?? ctx.target?.machine ?? null;
  const targetRoot =
    ctx.target?.kind === 'session' ? ctx.target.checkoutRoot : ctx.target?.folder;
  const expectedCheckoutRoot =
    ctx.pr.localRoot || project?.rootPath || targetRoot || undefined;

  void (async () => {
    try {
      const expectedSource = project
        ? await resolveExpectedSourceForProject(project.machine)
        : await resolveExpectedSourceForTarget(ctx.target);
      if (disposed || !ctx.isCurrent()) return;
      handle = launchGitOperation({
        action,
        session,
        projectId: project?.id ?? null,
        expectedRepository: ctx.pr.repository,
        expectedCheckoutRoot,
        expectedSource,
        args,
        onComplete(opStatus) {
          handle = null;
          if (disposed || !ctx.isCurrent()) return;
          if (opStatus.state === 'succeeded') {
            callbacks.onSucceeded(opStatus.result);
          } else {
            invalidateExpectedSourceIfStale(opStatus.error, ownerMachine);
            callbacks.onFailed(
              opStatus.error || `GitHub ${action} failed.`,
              opStatus.state === 'uncertain'
            );
          }
        },
        onTransportError(message, uncertain) {
          handle = null;
          invalidateExpectedSourceIfStale(message, ownerMachine);
          if (!disposed && ctx.isCurrent()) callbacks.onFailed(message, uncertain);
        }
      });
    } catch (reason) {
      invalidateExpectedSourceIfStale(reason, ownerMachine);
      if (!disposed && ctx.isCurrent()) {
        callbacks.onFailed(reason instanceof Error ? reason.message : String(reason), false);
      }
    }
  })();

  return {
    dispose() {
      disposed = true;
      handle?.dispose();
      handle = null;
    }
  };
}
