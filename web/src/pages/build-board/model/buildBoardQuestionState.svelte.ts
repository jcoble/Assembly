/**
 * Reactive Svelte 5 instance of `BuildBoardAnswerQueue` backed by `SvelteSet`/`SvelteMap`.
 */

import { SvelteMap, SvelteSet } from 'svelte/reactivity';
import { submitBuildBoardQuestionAnswer } from '../api/buildBoardSource';
import { BuildBoardAnswerQueue } from './buildBoardAnswerQueue';
import type { BuildBoardQuestion } from './buildBoardRecords';

export const buildBoardAnswerCoordinator = new BuildBoardAnswerQueue<BuildBoardQuestion>(
  submitBuildBoardQuestionAnswer,
  {
    answering: new SvelteSet<string>(),
    failedRetry: new SvelteMap<string, string>()
  }
);
