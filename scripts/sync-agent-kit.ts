#!/usr/bin/env node
// Syncs Assembly's canonical scripts/agent-kit/ into the global jcoble-workflow AGY plugin,
// mirrors rules/AGENTS.md to ~/.codex/AGENTS.md, wires ~/.claude/CLAUDE.md, retires stale
// skills, and disables conflicting mattpocock-skills in ~/.claude/settings.json.
// Never touches ~/.gemini/config/config.json. Works identically on Linux and macOS.
import { randomBytes } from 'node:crypto';
import {
  chmodSync,
  lstatSync,
  mkdirSync,
  readdirSync,
  readFileSync,
  readlinkSync,
  renameSync,
  rmdirSync,
  rmSync,
  statSync,
  writeFileSync
} from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

export interface SyncOptions {
  home?: string;
  dryRun?: boolean;
  pruneGlobalProjectSkills?: boolean;
  kitRoot?: string;
}

export interface SyncAction {
  kind: 'write' | 'remove';
  path: string;
  detail: string;
}

export interface SyncSummary {
  dryRun: boolean;
  home: string;
  actions: SyncAction[];
  preservedSecrets: string[];
  unchangedCount: number;
}

const DEFAULT_KIT_ROOT = fileURLToPath(new URL('./agent-kit', import.meta.url));
const PLUGIN_NAME = 'jcoble-workflow';
const CODEX_HEADER =
  '<!-- Generated from scripts/agent-kit/rules/AGENTS.md by scripts/sync-agent-kit.ts — edit the source and re-run sync. -->\n';
const CLAUDE_INCLUDE_LINE = '@../.codex/AGENTS.md';
const CONFLICTING_CLAUDE_PLUGIN = 'mattpocock-skills@claude-plugins-official';
const GLOBAL_PROJECT_SKILLS = ['assembly-orchestrate', 'committee'] as const;

function safeLstat(targetPath: string) {
  try {
    return lstatSync(targetPath);
  } catch (err) {
    if ((err as NodeJS.ErrnoException).code === 'ENOENT') return null;
    throw err;
  }
}

function shouldSkipSourceName(name: string): boolean {
  return name === '.DS_Store' || name === '.env' || name.startsWith('.env.') || name.endsWith('.test.ts');
}

function walkSourceFiles(root: string, current = root, out: string[] = []): string[] {
  for (const entry of readdirSync(current).sort()) {
    if (shouldSkipSourceName(entry)) continue;
    const full = join(current, entry);
    const st = statSync(full);
    if (st.isDirectory()) walkSourceFiles(root, full, out);
    else if (st.isFile()) out.push(relative(root, full).split(sep).join('/'));
  }
  return out;
}

function isPlainObject(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === 'object' && !Array.isArray(value);
}

function isFileIdentical(target: string, desired: Buffer, desiredMode?: number): boolean {
  const st = safeLstat(target);
  if (!st || !st.isFile() || st.isSymbolicLink()) return false;
  if (desiredMode !== undefined && (st.mode & 0o777) !== (desiredMode & 0o777)) return false;
  const current = readFileSync(target);
  return current.equals(desired);
}

/** Atomically replaces targetPath using a same-directory temp file + renameSync. */
function writeFileAtomic(targetPath: string, data: Buffer, mode: number, boundaryRoot?: string): void {
  const parent = dirname(targetPath);
  if (boundaryRoot) {
    ensureDirChainClear(boundaryRoot, parent);
  }
  mkdirSync(parent, { recursive: true });

  const existing = safeLstat(targetPath);
  if (existing && existing.isDirectory()) {
    rmSync(targetPath, { recursive: true, force: true });
  }

  const tmpPath = `${targetPath}.tmp.${process.pid}.${randomBytes(6).toString('hex')}`;
  try {
    writeFileSync(tmpPath, data, { mode });
    chmodSync(tmpPath, mode);
    renameSync(tmpPath, targetPath);
  } catch (err) {
    rmSync(tmpPath, { force: true });
    throw err;
  }
}

/** Removes any non-directory obstacle inside boundaryRoot along dirPath before mkdirSync. */
function ensureDirChainClear(boundaryRoot: string, dirPath: string): void {
  const rel = relative(boundaryRoot, dirPath);
  if (!rel || rel.startsWith('..')) return;
  let cursor = boundaryRoot;
  for (const part of rel.split(sep)) {
    cursor = join(cursor, part);
    const st = safeLstat(cursor);
    if (st && !st.isDirectory()) {
      rmSync(cursor, { force: true });
    }
  }
}

function syncPluginDirectory(
  kitRoot: string,
  pluginDest: string,
  dryRun: boolean,
  actions: SyncAction[]
): number {
  let unchanged = 0;
  const sourceRelFiles = walkSourceFiles(kitRoot);
  const sourceSet = new Set(sourceRelFiles);
  const neededDirs = new Set<string>(['']);
  for (const rel of sourceRelFiles) {
    let dir = dirname(rel);
    while (dir && dir !== '.') {
      neededDirs.add(dir.split(sep).join('/'));
      dir = dirname(dir);
    }
  }

  // Write/update all canonical files first so plugin.json and hooks.json are never absent.
  for (const rel of sourceRelFiles) {
    const src = join(kitRoot, rel);
    const dst = join(pluginDest, rel);
    const srcStat = statSync(src);
    const mode = (srcStat.mode & 0o111) !== 0 ? 0o755 : 0o644;
    const content = readFileSync(src);

    if (isFileIdentical(dst, content, mode)) {
      unchanged += 1;
      continue;
    }

    const exists = safeLstat(dst) !== null;
    actions.push({ kind: 'write', path: dst, detail: exists ? 'update plugin file' : 'create plugin file' });
    if (!dryRun) {
      writeFileAtomic(dst, content, mode, pluginDest);
    }
  }

  // Remove stale files, symlinks, and empty/unneeded directories strictly inside pluginDest.
  const destStat = safeLstat(pluginDest);
  if (destStat && destStat.isDirectory()) {
    pruneStaleInsidePlugin(pluginDest, pluginDest, sourceSet, neededDirs, dryRun, actions);
  }

  return unchanged;
}

function pruneStaleInsidePlugin(
  pluginRoot: string,
  currentDir: string,
  sourceSet: Set<string>,
  neededDirs: Set<string>,
  dryRun: boolean,
  actions: SyncAction[]
): void {
  for (const entry of readdirSync(currentDir).sort()) {
    const full = join(currentDir, entry);
    const rel = relative(pluginRoot, full).split(sep).join('/');
    const st = safeLstat(full);
    if (!st) continue;

    if (st.isSymbolicLink() || !st.isDirectory()) {
      if (!sourceSet.has(rel)) {
        actions.push({ kind: 'remove', path: full, detail: 'remove stale plugin entry' });
        if (!dryRun) rmSync(full, { force: true });
      }
      continue;
    }

    // Recurse into real subdirectories only (symlinks were handled above and never traversed).
    pruneStaleInsidePlugin(pluginRoot, full, sourceSet, neededDirs, dryRun, actions);
    if (!neededDirs.has(rel)) {
      actions.push({ kind: 'remove', path: full, detail: 'remove stale plugin directory' });
      if (!dryRun) {
        try {
          rmdirSync(full);
        } catch {
          rmSync(full, { recursive: true, force: true });
        }
      }
    }
  }
}

function syncCodexRules(kitRoot: string, home: string, dryRun: boolean, actions: SyncAction[]): number {
  const rulesSrc = join(kitRoot, 'rules', 'AGENTS.md');
  const codexDest = join(home, '.codex', 'AGENTS.md');
  const desired = Buffer.from(`${CODEX_HEADER}\n${readFileSync(rulesSrc, 'utf8')}`, 'utf8');

  if (isFileIdentical(codexDest, desired, 0o644)) return 1;
  actions.push({ kind: 'write', path: codexDest, detail: 'mirror global rules/AGENTS.md' });
  if (!dryRun) writeFileAtomic(codexDest, desired, 0o644);
  return 0;
}

function syncClaudeRulesPointer(home: string, dryRun: boolean, actions: SyncAction[]): number {
  const claudeFile = join(home, '.claude', 'CLAUDE.md');
  const st = safeLstat(claudeFile);

  let nextText: string;
  if (!st || !st.isFile()) {
    nextText = `# CLAUDE.md\n\n${CLAUDE_INCLUDE_LINE}\n`;
  } else {
    const current = readFileSync(claudeFile, 'utf8');
    const hasInclude = current.split(/\r?\n/).some((line) => line.trim() === CLAUDE_INCLUDE_LINE);
    if (hasInclude) return 1;
    const separator = current.length === 0 || current.endsWith('\n') ? '' : '\n';
    nextText = `${current}${separator}${CLAUDE_INCLUDE_LINE}\n`;
  }

  actions.push({ kind: 'write', path: claudeFile, detail: `ensure ${CLAUDE_INCLUDE_LINE}` });
  if (!dryRun) writeFileAtomic(claudeFile, Buffer.from(nextText, 'utf8'), 0o644);
  return 0;
}

function isSecretFileName(name: string): boolean {
  return (
    name === '.env' ||
    name.startsWith('.env.') ||
    name.endsWith('.pem') ||
    name.endsWith('.key') ||
    name === 'credentials.json'
  );
}

function hasSecretFiles(dirPath: string): boolean {
  for (const entry of readdirSync(dirPath)) {
    const full = join(dirPath, entry);
    const st = safeLstat(full);
    if (!st || st.isSymbolicLink()) continue;
    if (st.isDirectory()) {
      if (hasSecretFiles(full)) return true;
    } else if (isSecretFileName(entry)) {
      return true;
    }
  }
  return false;
}

/** Deletes non-secret entries and empty subdirs inside dirPath while preserving secret files in place. */
function pruneNonSecretEntries(
  dirPath: string,
  detail: string,
  dryRun: boolean,
  actions: SyncAction[],
  preservedSecrets: string[]
): boolean {
  let keptSecret = false;
  for (const entry of readdirSync(dirPath).sort()) {
    const full = join(dirPath, entry);
    const st = safeLstat(full);
    if (!st) continue;

    if (!st.isSymbolicLink() && st.isDirectory()) {
      const childKept = pruneNonSecretEntries(full, detail, dryRun, actions, preservedSecrets);
      if (childKept) {
        keptSecret = true;
      } else {
        actions.push({ kind: 'remove', path: full, detail });
        if (!dryRun) {
          try {
            rmdirSync(full);
          } catch {
            rmSync(full, { recursive: true, force: true });
          }
        }
      }
      continue;
    }

    if (!st.isSymbolicLink() && isSecretFileName(entry)) {
      keptSecret = true;
      preservedSecrets.push(full);
      continue;
    }

    actions.push({ kind: 'remove', path: full, detail });
    if (!dryRun) rmSync(full, { force: true });
  }
  return keptSecret;
}

function removeIfExists(
  targetPath: string,
  detail: string,
  dryRun: boolean,
  actions: SyncAction[],
  preservedSecrets: string[]
): void {
  const st = safeLstat(targetPath);
  if (!st) return;
  if (!st.isSymbolicLink() && st.isDirectory() && hasSecretFiles(targetPath)) {
    pruneNonSecretEntries(targetPath, detail, dryRun, actions, preservedSecrets);
    return;
  }
  actions.push({ kind: 'remove', path: targetPath, detail });
  if (!dryRun) rmSync(targetPath, { recursive: true, force: true });
}

/** Removes a ~/.claude/skills/<name> symlink only if it points to .agents/skills/<name>. */
function removeMatchingClaudeSymlink(
  home: string,
  skillName: string,
  detail: string,
  dryRun: boolean,
  actions: SyncAction[]
): void {
  const linkPath = join(home, '.claude', 'skills', skillName);
  const st = safeLstat(linkPath);
  if (!st || !st.isSymbolicLink()) return;
  const linkTarget = readlinkSync(linkPath);
  const normalized = linkTarget.replace(/\\/g, '/').replace(/\/+$/, '');
  if (normalized.endsWith(`.agents/skills/${skillName}`)) {
    actions.push({ kind: 'remove', path: linkPath, detail });
    if (!dryRun) rmSync(linkPath, { force: true });
  }
}

function retireSkills(
  home: string,
  pruneGlobalProjectSkills: boolean,
  dryRun: boolean,
  actions: SyncAction[],
  preservedSecrets: string[]
): void {
  removeIfExists(
    join(home, '.agents', 'skills', 'orchestrating'),
    'remove retired orchestrating skill',
    dryRun,
    actions,
    preservedSecrets
  );
  removeMatchingClaudeSymlink(home, 'orchestrating', 'remove stale orchestrating symlink', dryRun, actions);
  removeIfExists(
    join(home, '.claude', 'skills', 'capture-task'),
    'remove retired Claude capture-task skill',
    dryRun,
    actions,
    preservedSecrets
  );

  if (pruneGlobalProjectSkills) {
    for (const skill of GLOBAL_PROJECT_SKILLS) {
      removeIfExists(
        join(home, '.agents', 'skills', skill),
        `prune global project skill ${skill}`,
        dryRun,
        actions,
        preservedSecrets
      );
      removeMatchingClaudeSymlink(home, skill, `remove stale ${skill} symlink`, dryRun, actions);
    }
  }
}

function disableConflictingClaudePlugin(home: string, dryRun: boolean, actions: SyncAction[]): number {
  const settingsPath = join(home, '.claude', 'settings.json');
  const st = safeLstat(settingsPath);
  if (!st || !st.isFile()) return 0;

  const raw = readFileSync(settingsPath, 'utf8');
  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch (err) {
    throw new Error(`Invalid JSON in ${settingsPath}: ${String(err)}`);
  }
  if (!isPlainObject(parsed)) {
    throw new Error(`Expected JSON object in ${settingsPath}`);
  }

  const enabledPlugins = isPlainObject(parsed.enabledPlugins) ? parsed.enabledPlugins : {};
  if (enabledPlugins[CONFLICTING_CLAUDE_PLUGIN] === false) return 1;

  const updated = {
    ...parsed,
    enabledPlugins: {
      ...enabledPlugins,
      [CONFLICTING_CLAUDE_PLUGIN]: false
    }
  };
  const mode = st.mode & 0o777;
  actions.push({
    kind: 'write',
    path: settingsPath,
    detail: `disable ${CONFLICTING_CLAUDE_PLUGIN}`
  });
  if (!dryRun) {
    writeFileAtomic(settingsPath, Buffer.from(`${JSON.stringify(updated, null, 2)}\n`, 'utf8'), mode);
  }
  return 0;
}

export function syncAgentKit(options: SyncOptions = {}): SyncSummary {
  const home = resolve(options.home ?? homedir());
  const dryRun = options.dryRun ?? false;
  const pruneGlobalProjectSkills = options.pruneGlobalProjectSkills ?? false;
  const kitRoot = resolve(options.kitRoot ?? DEFAULT_KIT_ROOT);

  if (!safeLstat(join(kitRoot, 'plugin.json')) || !safeLstat(join(kitRoot, 'rules', 'AGENTS.md'))) {
    throw new Error(`Invalid agent-kit source directory: ${kitRoot}`);
  }

  const actions: SyncAction[] = [];
  const preservedSecrets: string[] = [];
  let unchangedCount = 0;

  // Note: NEVER reads, writes, creates, or touches <home>/.gemini/config/config.json.
  const pluginDest = join(home, '.gemini', 'config', 'plugins', PLUGIN_NAME);
  unchangedCount += syncPluginDirectory(kitRoot, pluginDest, dryRun, actions);
  unchangedCount += syncCodexRules(kitRoot, home, dryRun, actions);
  unchangedCount += syncClaudeRulesPointer(home, dryRun, actions);
  retireSkills(home, pruneGlobalProjectSkills, dryRun, actions, preservedSecrets);
  unchangedCount += disableConflictingClaudePlugin(home, dryRun, actions);

  return { dryRun, home, actions, preservedSecrets, unchangedCount };
}

export function parseCliArgs(argv: string[]): SyncOptions & { help?: boolean } {
  const opts: SyncOptions & { help?: boolean } = {};
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--dry-run') {
      opts.dryRun = true;
    } else if (arg === '--prune-global-project-skills') {
      opts.pruneGlobalProjectSkills = true;
    } else if (arg === '--home') {
      const value = argv[++i];
      if (!value || value.startsWith('-')) throw new Error('--home requires a directory path');
      opts.home = value;
    } else if (arg.startsWith('--home=')) {
      const value = arg.slice('--home='.length);
      if (!value) throw new Error('--home= requires a directory path');
      opts.home = value;
    } else if (arg === '-h' || arg === '--help') {
      opts.help = true;
    } else {
      throw new Error(`Unknown option: ${arg}`);
    }
  }
  return opts;
}

function printSummary(summary: SyncSummary): void {
  const prefix = summary.dryRun ? '[dry-run] ' : '';
  console.log(`${prefix}sync-agent-kit (${PLUGIN_NAME}) -> ${summary.home}`);
  for (const action of summary.actions) {
    const verb = action.kind === 'write' ? 'WRITE ' : 'REMOVE';
    console.log(`  ${prefix}${verb} ${action.path} (${action.detail})`);
  }
  for (const secretPath of summary.preservedSecrets) {
    console.log(`  ${prefix}PRESERVED secret file: ${secretPath}`);
  }
  console.log(
    `${prefix}Done: ${summary.actions.length} change(s), ${summary.unchangedCount} unchanged${
      summary.preservedSecrets.length ? `, ${summary.preservedSecrets.length} secret file(s) preserved` : ''
    }.`
  );
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    const opts = parseCliArgs(process.argv.slice(2));
    if (opts.help) {
      console.log(
        'Usage: node scripts/sync-agent-kit.ts [--dry-run] [--home <dir>] [--prune-global-project-skills]'
      );
      process.exit(0);
    }
    const summary = syncAgentKit(opts);
    printSummary(summary);
  } catch (err) {
    console.error(`sync-agent-kit: ${err instanceof Error ? err.message : String(err)}`);
    process.exit(1);
  }
}
