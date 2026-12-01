// The bench's build step: the desktop (with shared content-addressed binary cache) and the backend,
// each only when its inputs changed (dev-build-cache.ts). Run by scripts/bench.sh with DATA set.
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import { ensureBuild, ensureDesktopBinary, type DesktopBuildProfile } from '../dev-build-cache.ts';

const root = process.cwd();
const data = process.env.DATA;
if (!data) throw new Error('DATA is not set; source scripts/lane-env.sh');

let releaseMode = process.env.ASSEMBLY_UI_CHECK_RELEASE === '1' || process.env.ASSEMBLY_UI_CHECK_RELEASE === 'true';
for (const arg of process.argv.slice(2)) {
  if (arg === '--release') releaseMode = true;
  else if (arg === '--debug') releaseMode = false;
  else {
    console.error(`unknown build flag: ${arg}`);
    process.exit(2);
  }
}

const defaultPathPrefix = `${join(homedir(), '.local/bin')}:${join(homedir(), '.cargo/bin')}`;

async function run(tool: string, args: string[], env: NodeJS.ProcessEnv = {}): Promise<void> {
  const currentPath = env.PATH ?? process.env.PATH ?? '';
  const mergedPath = currentPath ? `${defaultPathPrefix}:${currentPath}` : defaultPathPrefix;
  const child = spawn('nice', ['-n', '10', tool, ...args], {
    cwd: root,
    env: { ...process.env, ...env, PATH: mergedPath },
    stdio: 'inherit',
  });
  const [code, signal] = await once(child, 'exit');
  if (code !== 0) throw new Error(`${tool} ${args[0]} failed (${signal ?? code})`);
}

const profile: DesktopBuildProfile = releaseMode ? 'release' : 'debug';
const desktop = join(data, 'target', profile, 'assembly-desktop');
const desktopResult = await ensureDesktopBinary({
  root,
  output: desktop,
  profile,
  build: async () => {
    if (releaseMode) {
      if (!existsSync(join(root, 'web/node_modules'))) {
        await run('pnpm', ['--dir', 'web', 'install', '--frozen-lockfile', '--prefer-offline']);
      }
      await run('pnpm', ['--dir', 'web', 'build']);
      console.log('web built');
      await run('cargo', ['build', '--release', '--locked', '--manifest-path', 'desktop/Cargo.toml'], {
        CARGO_TARGET_DIR: join(data, 'target'),
      });
    } else {
      await run('cargo', ['build', '--locked', '--manifest-path', 'desktop/Cargo.toml'], {
        CARGO_TARGET_DIR: join(data, 'target'),
        CARGO_PROFILE_DEV_DEBUG: '0',
        CARGO_INCREMENTAL: '0',
      });
    }
  },
});
if (desktopResult.status === 'cached') {
  console.log(`desktop restored from cache (${profile}, ${desktopResult.key.slice(0, 12)})`);
} else {
  console.log(desktopResult.status === 'built' ? `desktop built (${profile})` : `desktop unchanged (${profile})`);
}

const backend = join(data, 'ui-check/backend');
const published = await ensureBuild(root, 'backend', [join(backend, 'Assembly.Desktop')], () =>
  run('dotnet', ['publish', '-c', 'Release', '-o', backend, 'dotnet/Assembly.Desktop'],
    { MSBUILDDISABLENODEREUSE: '1', NUGET_HTTP_CACHE_PATH: join(data, 'ui-check/nuget-http-cache') }));
console.log(published ? 'backend published' : 'backend unchanged');
