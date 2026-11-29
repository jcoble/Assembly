export {
  parseUnifiedDiff,
  summarizeParsedDiff,
  type DiffHunk,
  type DiffLine,
  type DiffLineKind,
  type DiffSection,
  type ParsedDiff
} from './model/parseUnifiedDiff';
export {
  changedFileTree,
  diffTextOf,
  parsedDiffOf,
  splitDiffByFile,
  splitRows,
  unifiedRows,
  type DiffRow,
  type GapRow,
  type SplitRow,
  type TreeEntry
} from './model/diffRows';
export { default as MultiFileDiff } from './ui/MultiFileDiff.svelte';
export { default as GitDiffView } from './ui/GitDiffView.svelte';
