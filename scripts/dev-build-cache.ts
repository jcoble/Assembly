import { promises as fs } from 'node:fs';
import { createHash, randomUUID } from 'node:crypto';
import { homedir } from 'node:os';
import { basename, dirname, join, posix, sep } from 'node:path';
import { command } from './dev-remote-process.ts';
import { backendInput } from './dev-remote-identity.ts';

export type DesktopBuildProfile = 'debug' | 'release';
export type DesktopBuildOptions = {
  profile?: DesktopBuildProfile;
  embeddedWebDir?: string;
};

async function collectDirectoryHashes(directory: string): Promise<string[]> {
  let rootInfo;
  try {
    rootInfo = await fs.lstat(directory);
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === 'ENOENT') {
      throw new Error(`embedded web build directory is missing: ${directory}`);
    }
    throw error;
  }
  if (!rootInfo.isDirectory()) throw new Error(`embedded web build path must be a directory: ${directory}`);
  const entries: string[] = [];
  const walk = async (current: string, relPrefix: string): Promise<void> => {
    const children = (await fs.readdir(current, { withFileTypes: true })).sort((a, b) => a.name.localeCompare(b.name));
    for (const child of children) {
      const full = join(current, child.name);
      const rel = relPrefix ? `${relPrefix}/${child.name}` : child.name;
      const info = await fs.lstat(full);
      if (info.isDirectory()) {
        await walk(full, rel);
      } else if (info.isFile()) {
        const digest = createHash('sha256').update(await fs.readFile(full)).digest('hex');
        const normalized = rel.split(sep).join(posix.sep);
        entries.push(`web-build ${digest}\t${normalized}`);
      } else {
        throw new Error(`embedded web build input must be a regular file: ${rel}`);
      }
    }
  };
  await walk(directory, '');
  if (!entries.length) throw new Error(`embedded web build directory is empty: ${directory}`);
  return entries.sort();
}

export async function buildInputIdentity(root: string, kind: 'backend' | 'desktop', options?: DesktopBuildOptions) {
  const profile: DesktopBuildProfile = kind === 'desktop' ? (options?.profile ?? 'debug') : 'debug';
  const selected = (file: string) => kind === 'backend'
    ? backendInput(file) || file.startsWith('dotnet/Assembly.Desktop/')
    : file.startsWith('desktop/') && !file.startsWith('desktop/target/');
  const [indexed, dirty, untracked] = await Promise.all([
    command('git', ['ls-files', '--stage', '-z'], { cwd: root, raw: true }),
    command('git', ['diff', '--name-only', '-z'], { cwd: root, raw: true }),
    command('git', ['ls-files', '--others', '--exclude-standard', '-z'], { cwd: root, raw: true }),
  ]);
  const entries = new Map<string, string>();
  for (const item of indexed.split('\0').filter(Boolean)) {
    const tab = item.indexOf('\t'), file = item.slice(tab + 1); if (!selected(file)) continue;
    const [mode, blob, stage] = item.slice(0, tab).split(' ');
    if (stage !== '0') throw Error('unmerged build input: ' + file);
    entries.set(file, mode + ' ' + blob + '\t' + file);
  }
  for (const file of new Set([...dirty.split('\0'), ...untracked.split('\0')].filter(file => file && selected(file)))) {
    try {
      const info = await fs.lstat(join(root, file));
      if (!info.isFile()) throw Error('build input must be a regular file: ' + file);
      const blob = await command('git', ['hash-object', '--', file], { cwd: root });
      entries.set(file, (info.mode & 0o111 ? '100755' : '100644') + ' ' + blob + '\t' + file);
    } catch (error) { if ((error as NodeJS.ErrnoException).code !== 'ENOENT') throw error; entries.delete(file); }
  }
  const flags = kind === 'desktop' && profile === 'release' ? 'release' : 'debug=0;incremental=0';
  const hash = createHash('sha256').update(JSON.stringify([kind, profile, process.platform, process.arch, flags]));
  for (const entry of [...entries.values()].sort()) hash.update(entry + '\0');
  if (kind === 'desktop' && profile === 'release') {
    const webDir = options?.embeddedWebDir ?? join(root, 'web/build');
    for (const entry of await collectDirectoryHashes(webDir)) hash.update(entry + '\0');
  }
  return hash.digest('hex');
}

export function defaultRustBinaryCacheDir(env: NodeJS.ProcessEnv = process.env, userHome = homedir()): string {
  const configured = env.ASSEMBLY_RUST_BIN_CACHE?.trim();
  return configured || join(userHome, '.cache', 'assembly-desktop-bins');
}

// Isolated copy into destination: uses CoW reflink when supported (never raw hardlinks), then renames atomically.
export async function copyBinaryIsolated(source: string, destination: string): Promise<void> {
  await fs.mkdir(dirname(destination), { recursive: true });
  const temporary = `${destination}.tmp.${randomUUID()}`;
  try {
    try {
      await command('cp', ['--reflink=auto', '--', source, temporary]);
    } catch {
      await fs.rm(temporary, { force: true });
      await fs.copyFile(source, temporary);
    }
    await fs.chmod(temporary, 0o755);
    await fs.rename(temporary, destination);
  } catch (error) {
    await fs.rm(temporary, { force: true });
    throw error;
  }
}

async function writeReceipt(file: string, state: unknown): Promise<void> {
  await fs.mkdir(dirname(file), { recursive: true });
  const temporary = file + '.' + randomUUID();
  await fs.writeFile(temporary, JSON.stringify(state), { flag: 'wx' });
  await fs.rename(temporary, file);
}

async function snapshotOutputs(kind: 'backend' | 'desktop', outputs: string[]) {
  const closure = kind === 'backend'
    ? (await fs.readdir(dirname(outputs[0]), { recursive: true })).filter(file => file !== 'lane.json').map(file => join(dirname(outputs[0]), file))
    : [];
  const files = await Promise.all([...new Set([...outputs, ...closure])].sort().map(async path => {
    const info = await fs.stat(path);
    return info.isFile() ? { path, bytes: info.size, modified: info.mtimeMs } : null;
  }));
  return files.filter(Boolean);
}

export async function ensureDesktopBinary(options: {
  root: string;
  output: string;
  profile?: DesktopBuildProfile;
  cacheDir?: string;
  embeddedWebDir?: string;
  build: () => Promise<void>;
}): Promise<{ status: 'unchanged' | 'cached' | 'built'; key: string; cachePath: string }> {
  const profile: DesktopBuildProfile = options.profile ?? 'debug';
  const key = await buildInputIdentity(options.root, 'desktop', { profile, embeddedWebDir: options.embeddedWebDir });
  const receiptName = profile === 'debug' ? 'dev-desktop-build.json' : `dev-desktop-${profile}-build.json`;
  const receiptFile = join(dirname(dirname(options.output)), receiptName);
  const cacheRoot = options.cacheDir ?? defaultRustBinaryCacheDir();
  const cachePath = join(cacheRoot, key, basename(options.output));

  try {
    const prior = JSON.parse(await fs.readFile(receiptFile, 'utf8'));
    if (prior.key === key && JSON.stringify(prior.outputs) === JSON.stringify(await snapshotOutputs('desktop', [options.output]))) {
      return { status: 'unchanged', key, cachePath };
    }
  } catch { }

  let hasCached = false;
  try {
    hasCached = (await fs.stat(cachePath)).isFile();
  } catch { }

  if (hasCached) {
    await copyBinaryIsolated(cachePath, options.output);
    await writeReceipt(receiptFile, { key, outputs: await snapshotOutputs('desktop', [options.output]) });
    return { status: 'cached', key, cachePath };
  }

  await fs.rm(receiptFile, { force: true });
  await options.build();
  const outputs = await snapshotOutputs('desktop', [options.output]);
  await copyBinaryIsolated(options.output, cachePath);
  await writeReceipt(receiptFile, { key, outputs });
  return { status: 'built', key, cachePath };
}

export async function ensureBuild(root: string, kind: 'backend' | 'desktop', outputs: string[], build: () => Promise<void>) {
  const key = await buildInputIdentity(root, kind), file = join(root, 'desktop/target', `dev-${kind}-build.json`);
  try {
    const prior = JSON.parse(await fs.readFile(file, 'utf8'));
    if (prior.key === key && JSON.stringify(prior.outputs) === JSON.stringify(await snapshotOutputs(kind, outputs))) return false;
  } catch { }
  await fs.rm(file, { force: true });
  await build();
  await writeReceipt(file, { key, outputs: await snapshotOutputs(kind, outputs) });
  return true;
}
