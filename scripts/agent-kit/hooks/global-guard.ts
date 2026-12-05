#!/usr/bin/env node
// Cross-project global PreToolUse safety hook for the jcoble-workflow plugin.
// Strictly zero-dependency and repo-agnostic (safe for Assembly, Rental Command, EdiPlatform, etc.):
//   1. Command-anchored denial of `git reset --hard`
//   2. Command-anchored denial of `pkill -f` / `pkill --full`
//   3. Notion Tasks `Status: "Todo"` denial (must be "To Do")
import { pathToFileURL } from 'node:url';

export interface PreToolUsePayload {
  toolCall?: {
    id?: string;
    name?: string;
    args?: Record<string, unknown>;
  };
  cwd?: string;
}

export interface PreToolUseDecision {
  decision: 'allow' | 'deny' | 'ask' | 'force_ask';
  reason?: string;
}

const NOTION_WRITE_TOOLS = new Set([
  'API-post-page',
  'API-patch-page',
  'notion-create-pages',
  'notion-update-page'
]);

const SIMPLE_WRAPPERS = new Set([
  'command',
  'builtin',
  'exec',
  'nohup',
  'time',
  '!',
  '{',
  '}',
  'if',
  'then',
  'elif',
  'else',
  'do',
  'while',
  'until'
]);

const GIT_ARG_FLAGS = new Set([
  '-C',
  '-c',
  '--git-dir',
  '--work-tree',
  '--namespace',
  '--config-env',
  '--super-prefix'
]);

const PKILL_SHORT_ARG_OPTS = new Set(['F', 'G', 'O', 'P', 'U', 'g', 's', 't', 'u']);
const PKILL_LONG_ARG_OPTS = new Set([
  '--pidfile',
  '--group',
  '--older',
  '--parent',
  '--uid',
  '--pgroup',
  '--session',
  '--terminal',
  '--euid',
  '--signal',
  '--ns',
  '--nslist'
]);

/** Splits a shell command into command word lists while respecting quotes and collecting nested substitutions. */
function splitShellCommands(command: string): string[][] {
  const segments: string[][] = [[]];
  const nested: string[] = [];
  let word = '';
  let quote: '' | "'" | '"' = '';
  let hasWord = false;

  const pushWord = () => {
    if (hasWord) {
      segments[segments.length - 1].push(word);
      word = '';
      hasWord = false;
    }
  };
  const newSegment = () => {
    pushWord();
    if (segments[segments.length - 1].length > 0) segments.push([]);
  };

  for (let i = 0; i < command.length; i++) {
    const ch = command[i];

    if (quote === "'") {
      if (ch === "'") quote = '';
      else word += ch;
      continue;
    }

    if (quote === '"') {
      if (ch === '\\' && i + 1 < command.length) {
        word += command[++i];
        continue;
      }
      if (ch === '"') {
        quote = '';
        continue;
      }
      if (ch === '$' && command[i + 1] === '(') {
        const end = findSubshellEnd(command, i + 2);
        if (end > i + 2) {
          nested.push(command.slice(i + 2, end));
          i = end;
          continue;
        }
      }
      if (ch === '`') {
        const end = command.indexOf('`', i + 1);
        if (end > i + 1) {
          nested.push(command.slice(i + 1, end));
          i = end;
          continue;
        }
      }
      word += ch;
      continue;
    }

    if (ch === '\\' && i + 1 < command.length) {
      word += command[++i];
      hasWord = true;
      continue;
    }
    if (ch === "'" || ch === '"') {
      quote = ch;
      hasWord = true;
      continue;
    }
    if (ch === '#' && !hasWord) {
      const nl = command.indexOf('\n', i);
      if (nl === -1) break;
      i = nl;
      newSegment();
      continue;
    }
    if (ch === '$' && command[i + 1] === '(') {
      i += 1;
      newSegment();
      continue;
    }
    if (';&|\n()`'.includes(ch)) {
      newSegment();
      continue;
    }
    if (/\s/.test(ch)) {
      pushWord();
      continue;
    }
    word += ch;
    hasWord = true;
  }

  pushWord();
  const result = segments.filter((seg) => seg.length > 0);
  for (const inner of nested) {
    result.push(...splitShellCommands(inner));
  }
  return result;
}

function findSubshellEnd(command: string, start: number): number {
  let depth = 1;
  let q: '' | "'" | '"' = '';
  for (let i = start; i < command.length; i++) {
    const c = command[i];
    if (q === "'") {
      if (c === "'") q = '';
      continue;
    }
    if (q === '"') {
      if (c === '\\') {
        i += 1;
        continue;
      }
      if (c === '"') q = '';
      continue;
    }
    if (c === '\\') {
      i += 1;
      continue;
    }
    if (c === "'" || c === '"') {
      q = c;
      continue;
    }
    if (c === '(') depth += 1;
    else if (c === ')') {
      depth -= 1;
      if (depth === 0) return i;
    }
  }
  return -1;
}

function unwrapCommand(rawWords: string[]): string[] {
  const words = [...rawWords];
  while (words.length > 0) {
    const head = words[0];
    if (/^[A-Za-z_][A-Za-z_0-9]*=/.test(head) || SIMPLE_WRAPPERS.has(head)) {
      words.shift();
      continue;
    }
    if (head === 'env') {
      words.shift();
      while (words.length > 0 && (words[0].startsWith('-') || /^[A-Za-z_][A-Za-z_0-9]*=/.test(words[0]))) {
        const opt = words.shift()!;
        if (opt === '--') break;
        if (opt === '-u' || opt === '--unset' || opt === '-C' || opt === '--chdir') words.shift();
      }
      continue;
    }
    if (head === 'sudo') {
      words.shift();
      while (words.length > 0 && words[0].startsWith('-')) {
        const opt = words.shift()!;
        if (opt === '--') break;
        if (opt === '-u' || opt === '-g' || opt === '-C' || opt === '-p') words.shift();
      }
      continue;
    }
    if (head === 'xargs') {
      words.shift();
      while (words.length > 0 && words[0].startsWith('-')) {
        const opt = words.shift()!;
        if (opt === '--') break;
        if (opt === '-n' || opt === '-P' || opt === '-I' || opt === '-L' || opt === '-d' || opt === '-E') {
          words.shift();
        }
      }
      continue;
    }
    if (head === 'nice') {
      words.shift();
      if (words[0] === '-n') {
        words.shift();
        words.shift();
      } else if (/^-\d+$/.test(words[0] ?? '')) {
        words.shift();
      }
      continue;
    }
    if (head === 'timeout') {
      words.shift();
      while (words.length > 0 && words[0].startsWith('-')) {
        const opt = words.shift()!;
        if (opt === '--') break;
        if (opt === '-s' || opt === '-k' || opt === '--signal' || opt === '--kill-after') words.shift();
      }
      if (words.length > 0) words.shift(); // duration operand
      continue;
    }
    break;
  }
  return words;
}

function isGitResetHard(words: string[]): boolean {
  if (!/(^|\/)git$/.test(words[0] ?? '')) return false;
  let i = 1;
  while (i < words.length && words[i].startsWith('-')) {
    const opt = words[i++];
    if (opt === '--') break;
    if (GIT_ARG_FLAGS.has(opt)) i += 1;
  }
  if (words[i] !== 'reset') return false;
  for (let j = i + 1; j < words.length; j++) {
    if (words[j] === '--') break;
    if (words[j] === '--hard') return true;
  }
  return false;
}

function isPkillFull(words: string[]): boolean {
  if (!/(^|\/)pkill$/.test(words[0] ?? '')) return false;
  for (let i = 1; i < words.length; i++) {
    const arg = words[i];
    if (arg === '--') break;
    if (arg === '--full') return true;
    if (PKILL_LONG_ARG_OPTS.has(arg)) {
      i += 1;
      continue;
    }
    if (arg.startsWith('--') || !arg.startsWith('-') || arg.length === 1) continue;
    if (/^-(?:SIG)?[A-Z][A-Z0-9]+$/.test(arg)) continue; // named signal (e.g. -TERM, -SIGFPE)
    for (let k = 1; k < arg.length; k++) {
      const ch = arg[k];
      if (ch === 'f') return true;
      if (PKILL_SHORT_ARG_OPTS.has(ch)) {
        if (k === arg.length - 1) i += 1;
        break;
      }
    }
  }
  return false;
}

export function checkShellCommand(command: string, depth = 0): PreToolUseDecision {
  if (depth > 4) return { decision: 'allow' };
  for (const rawWords of splitShellCommands(command)) {
    const words = unwrapCommand(rawWords);
    if (words.length === 0) continue;

    if (words[0] === 'eval') {
      const inner = words.slice(1).join(' ');
      const res = checkShellCommand(inner, depth + 1);
      if (res.decision !== 'allow') return res;
      continue;
    }
    if (/(^|\/)(bash|sh|zsh|dash)$/.test(words[0])) {
      const cIdx = words.findIndex((w, idx) => idx > 0 && /^-[^-]*c/.test(w));
      const inner = cIdx >= 0 ? (words[cIdx + 1] === '--' ? words[cIdx + 2] : words[cIdx + 1]) : undefined;
      if (inner) {
        const res = checkShellCommand(inner, depth + 1);
        if (res.decision !== 'allow') return res;
      }
      continue;
    }

    if (isGitResetHard(words)) {
      return {
        decision: 'deny',
        reason:
          'Blocked: `git reset --hard` destroys uncommitted work. Inspect `git status` and `git diff`, use `git stash push -m` or targeted `git restore`, or get Jesse’s explicit permission.'
      };
    }
    if (isPkillFull(words)) {
      return {
        decision: 'deny',
        reason:
          'Blocked: `pkill -f` / `pkill --full` kills processes by command-line match and can terminate active agents or sibling lanes. Stop only exact saved PIDs.'
      };
    }
  }
  return { decision: 'allow' };
}

function parseMaybeJson(value: unknown, maxDepth = 3): unknown {
  let current = value;
  for (let i = 0; i < maxDepth && typeof current === 'string'; i++) {
    const trimmed = current.trim();
    if (!trimmed.startsWith('{') && !trimmed.startsWith('[') && !trimmed.startsWith('"')) break;
    try {
      const parsed = JSON.parse(trimmed);
      if (parsed === current) break;
      current = parsed;
    } catch {
      break;
    }
  }
  return current;
}

function unwrapString(value: unknown): string {
  const parsed = parseMaybeJson(value);
  return typeof parsed === 'string' ? parsed : '';
}

function isInvalidTodoValue(value: unknown): boolean {
  const unwrapped = parseMaybeJson(value);
  if (typeof unwrapped === 'string') return /^todo$/i.test(unwrapped.trim());
  if (!unwrapped || typeof unwrapped !== 'object') return false;
  const obj = unwrapped as Record<string, unknown>;
  const nestedStatus = obj.status as Record<string, unknown> | undefined;
  const nestedSelect = obj.select as Record<string, unknown> | undefined;
  const candidate = nestedStatus?.name ?? nestedSelect?.name ?? obj.name;
  return typeof candidate === 'string' && /^todo$/i.test(candidate.trim());
}

function propertiesHaveTodoStatus(rawProps: unknown): boolean {
  const props = parseMaybeJson(rawProps);
  if (!props || typeof props !== 'object' || Array.isArray(props)) return false;
  const record = props as Record<string, unknown>;
  if ('Status' in record && isInvalidTodoValue(record.Status)) return true;
  return false;
}

function containerHasTodoStatus(rawContainer: unknown): boolean {
  const container = parseMaybeJson(rawContainer);
  if (!container || typeof container !== 'object' || Array.isArray(container)) return false;
  const body = container as Record<string, unknown>;

  if (propertiesHaveTodoStatus(body.properties)) return true;

  const pages = parseMaybeJson(body.pages);
  if (Array.isArray(pages)) {
    for (const rawPage of pages) {
      const page = parseMaybeJson(rawPage);
      if (page && typeof page === 'object' && propertiesHaveTodoStatus((page as Record<string, unknown>).properties)) {
        return true;
      }
    }
  }

  return false;
}

export function checkNotionStatus(toolName: string, rawArgs: unknown): PreToolUseDecision {
  const parsedArgs = parseMaybeJson(rawArgs);
  const args = parsedArgs && typeof parsedArgs === 'object' && !Array.isArray(parsedArgs)
    ? (parsedArgs as Record<string, unknown>)
    : {};

  let effectiveArgs: unknown = args;
  let isNotionWrite =
    NOTION_WRITE_TOOLS.has(toolName) ||
    /^mcp__.*notion.*(?:create[-_]pages|update[-_]page|post[-_]page|patch[-_]page)$/i.test(toolName);

  if (toolName === 'call_mcp_tool' || toolName === 'mcp_tool') {
    const server = unwrapString(args.ServerName ?? args.serverName ?? args.server_name ?? args.server);
    const innerTool = unwrapString(args.ToolName ?? args.toolName ?? args.tool_name ?? args.tool ?? args.name);
    isNotionWrite =
      NOTION_WRITE_TOOLS.has(innerTool) ||
      (/notion/i.test(server) && /(create[-_]pages|update[-_]page|post[-_]page|patch[-_]page)/i.test(innerTool));
    effectiveArgs = parseMaybeJson(args.Arguments ?? args.arguments ?? args.args ?? args.input);
  }

  if (!isNotionWrite || !effectiveArgs || typeof effectiveArgs !== 'object' || Array.isArray(effectiveArgs)) {
    return { decision: 'allow' };
  }

  const body = effectiveArgs as Record<string, unknown>;
  const invalid = containerHasTodoStatus(body) || containerHasTodoStatus(body.data);

  if (invalid) {
    return {
      decision: 'deny',
      reason:
        'Blocked: Notion Command Center Tasks uses Status `"To Do"` (with a space), never `"Todo"`. Change Status to `"To Do"` and retry.'
    };
  }
  return { decision: 'allow' };
}

export function evaluateGlobalGuard(payload: PreToolUsePayload): PreToolUseDecision {
  const name = payload.toolCall?.name ?? '';
  const args = payload.toolCall?.args ?? {};

  if (name === 'run_command') {
    const command = args.CommandLine ?? args.command ?? args.cmd;
    if (typeof command !== 'string') return { decision: 'allow' };
    return checkShellCommand(command);
  }

  return checkNotionStatus(name, args);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let raw = '';
  for await (const chunk of process.stdin) raw += chunk;
  try {
    const payload = JSON.parse(raw) as PreToolUsePayload;
    process.stdout.write(JSON.stringify(evaluateGlobalGuard(payload)) + '\n');
  } catch (error) {
    process.stdout.write(
      JSON.stringify({
        decision: 'deny',
        reason: `Global PreToolUse guard could not parse input: ${String(error)}`
      }) + '\n'
    );
  }
}
