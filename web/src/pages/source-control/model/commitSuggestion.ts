import type { GitWorkingFile } from '@/entities/git-repository';

export const COMMIT_SUBJECT_LIMIT = 72;

const TOPIC_FOLDERS: ReadonlyArray<[RegExp, string]> = [
  [/(^|\/)docs?(\/|$)/i, 'the docs'],
  [/(^|\/)tests?(\/|$)/i, 'the tests'],
  [/(^|\/)__tests__(\/|$)/i, 'the tests'],
  [/\.test\.[a-z]+$/i, 'the tests'],
  [/\.spec\.[a-z]+$/i, 'the tests']
];

function isStaged(file: GitWorkingFile): boolean {
  return Boolean(file.indexStatus) && file.badge !== '?';
}

export function suggestCommitVerb(files: GitWorkingFile[]): string {
  if (files.length === 0) return 'Update';
  const badges = new Set(files.map((file) => file.badge));
  if (badges.size === 1) {
    const only = [...badges][0];
    if (only === 'A') return 'Add';
    if (only === 'D') return 'Remove';
    if (only === 'R') return 'Rename';
    if (only === 'C') return 'Copy';
  }
  return 'Update';
}

export function commonPathPrefix(paths: string[]): string {
  if (paths.length === 0) return '';
  const split = paths.map((path) => path.split('/').slice(0, -1));
  let prefix = split[0];
  for (const parts of split.slice(1)) {
    let index = 0;
    while (index < prefix.length && index < parts.length && prefix[index] === parts[index]) index++;
    prefix = prefix.slice(0, index);
  }
  return prefix.join('/');
}

function topicFor(paths: string[]): string {
  for (const [pattern, topic] of TOPIC_FOLDERS) {
    if (paths.every((path) => pattern.test(path))) return topic;
  }
  return '';
}

function shorten(subject: string): string {
  if (subject.length <= COMMIT_SUBJECT_LIMIT) return subject;
  return `${subject.slice(0, COMMIT_SUBJECT_LIMIT - 1).trimEnd()}…`;
}

export function suggestCommitMessage(files: GitWorkingFile[]): string {
  const staged = files.filter(isStaged);
  if (staged.length === 0) return '';

  const paths = staged.map((file) => file.relativePath);
  const verb = suggestCommitVerb(staged);
  const topic = topicFor(paths);

  if (topic) return shorten(`${verb} ${topic}`);
  if (staged.length === 1) return shorten(`${verb} ${paths[0]}`);

  const prefix = commonPathPrefix(paths);
  const many = `${staged.length} files`;
  return shorten(prefix ? `${verb} ${many} in ${prefix}` : `${verb} ${many}`);
}

export function describeCommitSuggestion(files: GitWorkingFile[]): string {
  const staged = files.filter(isStaged);
  if (staged.length === 0) {
    return 'Stage something first — a suggestion is read from the staged files.';
  }
  return 'Read from the staged file names. Edit it before committing.';
}
