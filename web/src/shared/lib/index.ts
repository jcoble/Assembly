export { cn } from './classNames';
export type {
  WithElementRef,
  WithoutChild,
  WithoutChildren,
  WithoutChildrenOrChild
} from './svelteElementProps';
export { createAbortScope, type AbortScope } from './abortScope.ts';
export {
  detectDefaultLocalMachineLabel,
  getLocalMachineLabel,
  setLocalMachineLabel
} from './localMachineLabel.ts';
export {
  formatClockTime,
  formatFullDateTime,
  formatFullTime,
  formatMonthDay,
  formatMonthDayTime,
  formatMonthDayYear,
  formatWeekdayTime
} from './dateFormat.ts';
export {
  exactLocalTime,
  formatAge,
  formatElapsed,
  formatLastActivity,
  formatRelativeAge,
  toEpochMs
} from './relativeTime.ts';
export { presentError, type PresentedError } from './errorPresentation';
export { compareSemver, isVersionNewer, parseSemver, type ParsedSemver } from './semver.ts';
export {
  encodeRemoteWorkspacePath,
  isRemoteWorkspacePath,
  parseRemoteWorkspacePath,
  type ParsedRemotePath
} from './remoteWorkspacePaths';
export { backendClockStore } from './backendClockStore.svelte';
export {
  cachedHighlight,
  fenceLanguage,
  hasGrammar,
  highlightCode,
  highlightSource,
  languageForPath,
  plainHighlightedLines,
  type CodeTokenClass,
  type HighlightedLine,
  type HighlightedSpan
} from './codeHighlight';
