import { resolveExpectedSourceForTarget } from '@/entities/git-repository';
import {
  launchGitOperation,
  type GitOperationAction,
  type GitOperationHandle,
  type PullRequestDetailDto
} from '@/shared/api';
import { workbenchTargetSessionField, type WorkbenchTarget } from '@/shared/routing';

export interface PullRequestOpCallbacks {
  onSucceeded: (result: unknown) => void;
  onFailed: (message: string, uncertain: boolean) => void;
}

export interface PullRequestOpContext {
  pr: PullRequestDetailDto;
  target: WorkbenchTarget | null;
  projectId: string | null;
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
  const session = ctx.projectId
    ? null
    : ctx.target
      ? workbenchTargetSessionField(ctx.target)
      : null;

  void (async () => {
    try {
      const expectedSource = ctx.projectId
        ? null
        : await resolveExpectedSourceForTarget(ctx.target);
      if (disposed || !ctx.isCurrent()) return;
      handle = launchGitOperation({
        action,
        session,
        projectId: ctx.projectId,
        expectedRepository: ctx.pr.repository,
        expectedSource,
        args,
        onComplete(opStatus) {
          handle = null;
          if (disposed || !ctx.isCurrent()) return;
          if (opStatus.state === 'succeeded') {
            callbacks.onSucceeded(opStatus.result);
          } else {
            callbacks.onFailed(
              opStatus.error || `GitHub ${action} failed.`,
              opStatus.state === 'uncertain'
            );
          }
        },
        onTransportError(message, uncertain) {
          handle = null;
          if (!disposed && ctx.isCurrent()) callbacks.onFailed(message, uncertain);
        }
      });
    } catch (reason) {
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
