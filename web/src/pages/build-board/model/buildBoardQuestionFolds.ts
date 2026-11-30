// Which Build Board questions the owner folded, kept across closing the board and app restarts.

export type BuildBoardFolds = Record<string, boolean>;
export const BUILD_BOARD_FOLDS_KEY = 'assembly.board.questionFolds';

/** A question the owner never folded starts expanded while open and collapsed once answered. */
export const isBuildBoardFoldOpen = (folds: BuildBoardFolds, id: string, answered: boolean): boolean =>
  folds[id] ?? !answered;

export function readBuildBoardFolds(storage: Storage | null): BuildBoardFolds {
  if (!storage) return {};
  try {
    const value: unknown = JSON.parse(storage.getItem(BUILD_BOARD_FOLDS_KEY) ?? '{}');
    return value && typeof value === 'object' && !Array.isArray(value) ? (value as BuildBoardFolds) : {};
  } catch {
    return {};
  }
}

export const BUILD_BOARD_MAX_FOLDS = 500;

export function writeBuildBoardFolds(storage: Storage | null, folds: BuildBoardFolds): void {
  if (!storage) return;
  try {
    storage.setItem(
      BUILD_BOARD_FOLDS_KEY,
      JSON.stringify(Object.fromEntries(Object.entries(folds).slice(-BUILD_BOARD_MAX_FOLDS)))
    );
  } catch {
    // Ignore storage quota / private mode failures.
  }
}
