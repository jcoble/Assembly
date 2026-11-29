import type { PullRequestSummaryDto } from '@/shared/api';

export interface PullRequestLink {
  repository: string;
  number: number;
}

export const pullRequestSelection = $state<{
  selected: PullRequestSummaryDto | null;
  link: PullRequestLink | null;
}>({
  selected: null,
  link: null
});
