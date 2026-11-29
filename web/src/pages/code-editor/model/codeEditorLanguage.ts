/**
 * Path -> `SourceRecord` and language detection for the Code Editor (`pages/code-editor/`).
 * Combines `sourceRecordFromPath.ts` and `editorLanguage.ts` from `mac-command-bar`.
 */

import {
  normalizeEditorPath,
  type SourceLanguage,
  type SourceRecord
} from './codeEditorTypes';

export const UNKNOWN_LANGUAGE: SourceLanguage = 'plain';

const BY_FILE_NAME: Record<string, SourceLanguage> = {
  dockerfile: 'dockerfile',
  containerfile: 'dockerfile',
  makefile: 'shell',
  '.env': 'ini',
  '.gitignore': 'ini',
  '.npmrc': 'ini',
  '.editorconfig': 'ini'
};

const BY_EXTENSION: Record<string, SourceLanguage> = {
  sql: 'sql',
  bash: 'shell',
  fish: 'shell',
  ps1: 'powershell',
  psm1: 'powershell',
  cjs: 'javascript',
  mts: 'typescript',
  cts: 'typescript',
  scss: 'scss',
  sass: 'scss',
  less: 'less',
  htm: 'html',
  vue: 'html',
  astro: 'html',
  svg: 'xml',
  xaml: 'xml',
  csproj: 'xml',
  fsproj: 'xml',
  vbproj: 'xml',
  props: 'xml',
  targets: 'xml',
  plist: 'xml',
  razor: 'razor',
  cshtml: 'razor',
  py: 'python',
  pyi: 'python',
  go: 'go',
  java: 'java',
  kt: 'kotlin',
  kts: 'kotlin',
  rb: 'ruby',
  php: 'php',
  fs: 'fsharp',
  fsx: 'fsharp',
  lua: 'lua',
  dart: 'dart',
  c: 'cpp',
  h: 'cpp',
  hh: 'cpp',
  hpp: 'cpp',
  hxx: 'cpp',
  cc: 'cpp',
  cpp: 'cpp',
  cxx: 'cpp',
  m: 'cpp',
  mm: 'cpp',
  graphql: 'graphql',
  gql: 'graphql',
  proto: 'protobuf',
  tf: 'hcl',
  tfvars: 'hcl',
  hcl: 'hcl',
  ini: 'ini',
  env: 'ini',
  cfg: 'ini',
  conf: 'ini',
  properties: 'ini',
  jsonc: 'json',
  json5: 'json',
  markdown: 'markdown',
  mdx: 'mdx'
};

export function fileNameFromPath(path: string): string {
  return path.split('/').filter(Boolean).at(-1) ?? 'file';
}

export function sourceLanguageForOpenPath(path: string): SourceLanguage {
  const normalizedPath = path.toLowerCase();
  if (normalizedPath.endsWith('.cs')) return 'csharp';
  if (normalizedPath.endsWith('.tsx')) return 'tsx';
  if (normalizedPath.endsWith('.ts')) return 'typescript';
  if (normalizedPath.endsWith('.jsx')) return 'jsx';
  if (normalizedPath.endsWith('.js') || normalizedPath.endsWith('.mjs')) return 'javascript';
  if (normalizedPath.endsWith('.svelte')) return 'svelte';
  if (normalizedPath.endsWith('.rs')) return 'rust';
  if (normalizedPath.endsWith('.swift')) return 'swift';
  if (normalizedPath.endsWith('.json')) return 'json';
  if (normalizedPath.endsWith('.md') || normalizedPath.endsWith('.mdx')) return 'markdown';
  if (normalizedPath.endsWith('.toml')) return 'toml';
  if (normalizedPath.endsWith('.yaml') || normalizedPath.endsWith('.yml')) return 'yaml';
  if (normalizedPath.endsWith('.css')) return 'css';
  if (normalizedPath.endsWith('.html')) return 'html';
  if (normalizedPath.endsWith('.xml')) return 'xml';
  if (normalizedPath.endsWith('.sh') || normalizedPath.endsWith('.zsh')) return 'shell';
  return UNKNOWN_LANGUAGE;
}

export function editorLanguageForPath(path: string): SourceLanguage {
  const fileName = path.split('/').filter(Boolean).at(-1)?.toLowerCase() ?? '';
  if (!fileName) return UNKNOWN_LANGUAGE;
  const byName = BY_FILE_NAME[fileName];
  if (byName) return byName;
  const dotIndex = fileName.lastIndexOf('.');
  if (dotIndex <= 0) return UNKNOWN_LANGUAGE;
  return BY_EXTENSION[fileName.slice(dotIndex + 1)] ?? UNKNOWN_LANGUAGE;
}

export function upgradeUnknownLanguage(
  path: string,
  language: SourceLanguage
): SourceLanguage {
  return language === UNKNOWN_LANGUAGE ? editorLanguageForPath(path) : language;
}

/**
 * Turns either a checkout-relative path (e.g. `src/index.ts`, what `.NET` uses)
 * or an absolute path under `projectRoot` into a consistent `SourceRecord`.
 */
export function sourceRecordFromPath(
  projectRoot: string | null | undefined,
  path: string,
  knownRecords: readonly SourceRecord[] = []
): SourceRecord {
  const normalizedRoot = projectRoot ? normalizeEditorPath(projectRoot) : '';
  const trimmed = normalizeEditorPath(path);
  const isAbsolute = trimmed.startsWith('/');
  const relativePath = isAbsolute
    ? normalizedRoot && trimmed.startsWith(`${normalizedRoot}/`)
      ? trimmed.slice(normalizedRoot.length + 1)
      : trimmed.replace(/^\/+/, '')
    : trimmed.replace(/^\.\//, '').replace(/^\/+/, '');
  const fullPath = isAbsolute
    ? trimmed
    : normalizedRoot
      ? `${normalizedRoot}/${relativePath}`
      : relativePath;

  const existingRecord = knownRecords.find(
    (record) => normalizeEditorPath(record.path) === fullPath
  );
  if (existingRecord) return existingRecord;

  const language = upgradeUnknownLanguage(fullPath, sourceLanguageForOpenPath(fullPath));
  return {
    path: fullPath,
    relativePath,
    fileName: fileNameFromPath(relativePath || fullPath),
    language,
    byteCount: 0
  };
}
