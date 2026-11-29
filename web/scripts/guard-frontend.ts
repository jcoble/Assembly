/**
 * Lightweight 6-rule architecture & hygiene guard for Assembly/web/ (FSD v2.1).
 * Run via: node web/scripts/guard-frontend.ts (or pnpm --dir web check).
 *
 * Rules:
 *   1. Zero @tauri-apps/* imports in web/src/.
 *   2. Zero Chat rows/ calls or subscriptions in web/src/ (GPUIKit owns Chat).
 *   3. Zero raw new WebSocket(...) outside web/src/shared/api/socket/.
 *   4. Zero setInterval polling anywhere in web/src/.
 *   5. FSD layer direction (routes > app > pages > features > entities > shared),
 *      zero cross-feature imports, and zero $lib imports.
 *   6. Every source file <= 600 lines and TypeScript-only (no .js/.mjs/.cjs in web/src).
 */

import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../src', import.meta.url));
const MAX_LINES = 600;
const SOURCE_EXTS = new Set(['.ts', '.svelte', '.css']);
const FORBIDDEN_JS_EXTS = new Set(['.js', '.mjs', '.cjs']);

const LAYER_RANK: Record<string, number> = {
  routes: 6,
  app: 5,
  pages: 4,
  features: 3,
  entities: 2,
  shared: 1
};

function walk(dir: string, out: string[] = []): string[] {
  for (const entry of readdirSync(dir)) {
    const full = join(dir, entry);
    const stat = statSync(full);
    if (stat.isDirectory()) walk(full, out);
    else out.push(full);
  }
  return out;
}

function stripComments(code: string): string {
  return code.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:])\/\/.*$/gm, '$1');
}

const failures: string[] = [];
const allFiles = walk(root);
let checked = 0;

for (const file of allFiles) {
  const rel = relative(root, file).split(sep).join('/');
  const dot = rel.lastIndexOf('.');
  const ext = dot >= 0 ? rel.slice(dot) : '';

  if (FORBIDDEN_JS_EXTS.has(ext)) {
    failures.push(`${rel}: JavaScript file forbidden (TypeScript only)`);
    continue;
  }
  if (!SOURCE_EXTS.has(ext)) continue;
  checked += 1;

  const text = readFileSync(file, 'utf8');
  const lines = text.split('\n');
  if (lines.length > MAX_LINES) {
    failures.push(`${rel}: ${lines.length} lines (limit ${MAX_LINES})`);
  }

  const code = ext === '.css' ? '' : stripComments(text);
  const isTest = rel.endsWith('.test.ts');

  if (/['"]@tauri-apps\//.test(code)) {
    failures.push(`${rel}: forbidden @tauri-apps/* import`);
  }

  if (!rel.startsWith('shared/api/socket/') && !isTest && /\bnew\s+WebSocket\s*\(/.test(code)) {
    failures.push(`${rel}: raw WebSocket construction outside shared/api/socket/`);
  }

  if (!isTest && /\bsetInterval\s*\(/.test(code)) {
    failures.push(`${rel}: forbidden setInterval polling (push state instead)`);
  }

  if (
    /\.call\s*(?:<[^>]*>)?\s*\(\s*['"]rows['"]/.test(code) ||
    /\.subscribe\s*(?:<[^>]*>)?\s*\(\s*['"]rows(?:\/[^'"]*)?['"]/.test(code)
  ) {
    failures.push(`${rel}: forbidden Chat 'rows' socket call/subscription in SvelteKit`);
  }

  const topSegment = rel.split('/')[0];
  const importerRank = LAYER_RANK[topSegment];
  const sliceMatch = rel.match(/^(pages|features|entities)\/([^/]+)\//);

  const importRegex = /(?:import|export)\s+(?:type\s+)?(?:[\s\S]*?\s+from\s+)?['"]([^'"]+)['"]/g;
  let match: RegExpExecArray | null;
  while ((match = importRegex.exec(code)) !== null) {
    const spec = match[1];
    if (spec.startsWith('$lib/') || spec === '$lib') {
      failures.push(`${rel}: forbidden legacy $lib import '${spec}' (use @/shared, @/entities, etc.)`);
      continue;
    }
    const aliasMatch = spec.match(/^@\/(app|pages|features|entities|shared)(?:\/([^/]+))?/);
    if (!aliasMatch || importerRank === undefined) continue;
    const targetLayer = aliasMatch[1];
    const targetSlice = aliasMatch[2];
    const targetRank = LAYER_RANK[targetLayer];

    if (topSegment === 'routes' && targetLayer !== 'app') {
      failures.push(`${rel}: routes may import only @/app (found '${spec}')`);
      continue;
    }
    if (targetRank > importerRank) {
      failures.push(`${rel}: upward FSD import ${topSegment} -> ${targetLayer} ('${spec}')`);
      continue;
    }
    if (targetRank === importerRank && sliceMatch && targetSlice && targetSlice !== sliceMatch[2]) {
      failures.push(`${rel}: cross-slice import ${topSegment}/${sliceMatch[2]} -> ${targetLayer}/${targetSlice} ('${spec}')`);
    }
  }
}

if (failures.length > 0) {
  console.error('guard-frontend: FAILED');
  for (const failure of failures) {
    console.error(`  - ${failure}`);
  }
  process.exit(1);
}

console.log(`guard-frontend: ok (${checked} files checked)`);
