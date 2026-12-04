// Quote- and heredoc-aware lightweight POSIX shell splitter for static guard inspection.
// Never executes commands; splits pipelines, simple commands, env assignments, redirects, and $(...)/`...`.
import { homedir } from 'node:os';

export interface ShellRedirect {
  op: string;
  target: string;
  isWrite: boolean;
}

export interface ShellStage {
  words: string[];
  env: Record<string, string>;
  chdir?: string;
  cmd: string;
  args: string[];
  redirects: ShellRedirect[];
  stdin: string;
  nestedCommands: string[];
  subshellDepth: number;
}

export interface ShellPipeline {
  stages: ShellStage[];
  subshellDepth: number;
}

const WRITE_REDIRECTS = new Set(['>', '>>', '>|', '&>', '&>>', '<>']);
const REDIRECT_OPS = ['&>>', '&>', '<<<', '<<-', '<<', '<>', '<&', '>>', '>&', '>|', '>', '<'];
const WRAPPERS = new Set([
  'command', 'builtin', 'env', 'nohup', 'setsid', 'time', 'exec', 'sudo',
  '{', '}', '!', 'if', 'then', 'elif', 'else', 'fi', 'do', 'done'
]);
const ENV_ASSIGN_RE = /^([A-Za-z_][A-Za-z_0-9]*)=(.*)$/;

export function expandHome(value: string): string {
  const home = homedir();
  return value
    .replace(/^~(?=\/|$)/, home)
    .replace(/^\$\{HOME\}(?=\/|$)|^\$HOME(?=\/|$)/, home);
}

interface RawStage {
  words: string[];
  redirects: ShellRedirect[];
  stdin: string;
  nestedCommands: string[];
  subshellDepth: number;
}

function finalizeStage(raw: RawStage): ShellStage {
  const words = [...raw.words];
  const env: Record<string, string> = {};
  let chdir: string | undefined;
  let i = 0;
  while (i < words.length) {
    const w = words[i];
    const assign = ENV_ASSIGN_RE.exec(w);
    if (assign) {
      env[assign[1]] = assign[2];
      i++;
      continue;
    }
    if (w === 'env') {
      i++;
      while (i < words.length) {
        const opt = words[i];
        if (opt === '--') { i++; break; }
        if (opt === '-i' || opt === '--ignore-environment') { i++; continue; }
        if (opt === '-u' || opt === '--unset') { i += 2; continue; }
        if (opt === '-C' || opt === '--chdir') { chdir = words[i + 1]; i += 2; continue; }
        if (opt.startsWith('--chdir=')) { chdir = opt.slice('--chdir='.length); i++; continue; }
        if (opt.startsWith('-C') && opt.length > 2) { chdir = opt.slice(2); i++; continue; }
        if (opt.startsWith('--unset=') || opt.startsWith('-u')) { i++; continue; }
        break;
      }
      continue;
    }
    if (w === 'command') {
      i++;
      while (i < words.length && words[i].startsWith('-')) {
        const opt = words[i++];
        if (opt === '--') break;
        if (/^-[pvV]+$/.test(opt)) continue;
        i--;
        break;
      }
      continue;
    }
    if (w === 'exec') {
      i++;
      while (i < words.length && words[i].startsWith('-')) {
        const opt = words[i++];
        if (opt === '--') break;
        if (opt === '-a') { i++; continue; }
        if (/^-[cl]+$/.test(opt) || opt.startsWith('-a')) continue;
        i--;
        break;
      }
      continue;
    }
    if (w === 'nohup' || w === 'setsid') {
      i++;
      while (i < words.length && words[i].startsWith('-')) {
        const opt = words[i++];
        if (opt === '--') break;
        if (opt === '-w' || opt === '--wait' || opt === '-c' || opt === '--ctty' || opt === '-f' || opt === '--fork') {
          continue;
        }
        i--;
        break;
      }
      continue;
    }
    if (w === 'sudo') {
      i++;
      while (i < words.length && words[i].startsWith('-')) {
        const opt = words[i];
        if (opt === '--') { i++; break; }
        i += ['-u', '-g', '-C', '-h', '-p', '-r', '-t'].includes(opt) ? 2 : 1;
      }
      continue;
    }
    if (WRAPPERS.has(w)) {
      i++;
      continue;
    }
    break;
  }
  const cmd = words[i] ?? '';
  const args = cmd ? words.slice(i + 1) : [];
  return {
    words: raw.words,
    env,
    chdir,
    cmd,
    args,
    redirects: raw.redirects,
    stdin: raw.stdin,
    nestedCommands: raw.nestedCommands,
    subshellDepth: raw.subshellDepth
  };
}

function extractParenSubstitution(command: string, startAfterOpen: number): { body: string; end: number } {
  let depth = 1;
  let quote = '';
  let i = startAfterOpen;
  for (; i < command.length; i++) {
    const c = command[i];
    if (quote === "'") { if (c === "'") quote = ''; continue; }
    if (quote === '"') {
      if (c === '\\') { i++; continue; }
      if (c === '"') quote = '';
      continue;
    }
    if (c === '\\') { i++; continue; }
    if (c === "'" || c === '"') { quote = c; continue; }
    if (c === '(') depth++;
    else if (c === ')') {
      depth--;
      if (depth === 0) return { body: command.slice(startAfterOpen, i), end: i };
    }
  }
  return { body: command.slice(startAfterOpen), end: command.length - 1 };
}

function extractBacktickSubstitution(command: string, startAfterTick: number): { body: string; end: number } {
  let i = startAfterTick;
  for (; i < command.length; i++) {
    const c = command[i];
    if (c === '\\') { i++; continue; }
    if (c === '`') return { body: command.slice(startAfterTick, i), end: i };
  }
  return { body: command.slice(startAfterTick), end: command.length - 1 };
}

export function parseShellPipelines(command: string): ShellPipeline[] {
  const rawPipelines: Array<{ stages: RawStage[]; subshellDepth: number }> = [];
  let subshellDepth = 0;
  const blankStage = (): RawStage => ({
    words: [],
    redirects: [],
    stdin: '',
    nestedCommands: [],
    subshellDepth
  });
  let currentPipeline: RawStage[] = [];
  let stage = blankStage();
  let word = '';
  let started = false;
  let quote = '';
  let quoted = false;
  let pendingRedirectOp: string | null = null;
  const heredocs: Array<{ delimiter: string; stripTabs: boolean; quoted: boolean; target: RawStage }> = [];

  const pushWord = () => {
    if (!started) return;
    if (pendingRedirectOp) {
      if (pendingRedirectOp === '<<' || pendingRedirectOp === '<<-') {
        heredocs.push({
          delimiter: word,
          stripTabs: pendingRedirectOp === '<<-',
          quoted,
          target: stage
        });
      } else if (pendingRedirectOp === '<<<') {
        stage.stdin += word + '\n';
      } else {
        stage.redirects.push({
          op: pendingRedirectOp,
          target: word,
          isWrite: WRITE_REDIRECTS.has(pendingRedirectOp)
        });
      }
      pendingRedirectOp = null;
    } else {
      stage.words.push(word);
    }
    word = '';
    started = false;
    quoted = false;
  };

  const endStage = (pipeContinues: boolean) => {
    pushWord();
    pendingRedirectOp = null;
    if (stage.words.length || stage.redirects.length || stage.stdin) {
      currentPipeline.push(stage);
      stage = blankStage();
    }
    if (!pipeContinues && currentPipeline.length) {
      rawPipelines.push({
        stages: currentPipeline,
        subshellDepth: currentPipeline[0].subshellDepth
      });
      currentPipeline = [];
    }
  };

  for (let i = 0; i < command.length; i++) {
    const c = command[i];
    if (quote === "'") {
      if (c === "'") quote = '';
      else word += c;
      continue;
    }
    if (quote === '"') {
      if (c === '"') { quote = ''; continue; }
      if (c === '\\') {
        const next = command[i + 1];
        if (next && '$`"\\\n'.includes(next)) {
          if (next !== '\n') word += next;
          i++;
        } else {
          word += c;
        }
        continue;
      }
      if (c === '$' && command[i + 1] === '(') {
        const sub = extractParenSubstitution(command, i + 2);
        stage.nestedCommands.push(sub.body);
        word += '$(' + sub.body + ')';
        i = sub.end;
        continue;
      }
      if (c === '`') {
        const sub = extractBacktickSubstitution(command, i + 1);
        stage.nestedCommands.push(sub.body);
        word += '`' + sub.body + '`';
        i = sub.end;
        continue;
      }
      word += c;
      continue;
    }

    if (c === '#' && !started) {
      while (i + 1 < command.length && command[i + 1] !== '\n') i++;
      continue;
    }
    if (c === '\\') {
      const next = command[i + 1];
      if (next !== undefined && next !== '\n') {
        word += next;
        started = true;
        quoted = true;
        i++;
      } else if (next === '\n') {
        i++;
      }
      continue;
    }
    if (c === '$' && command[i + 1] === "'") {
      // ANSI-C quoting $'...'
      started = true;
      quoted = true;
      i += 2;
      for (; i < command.length && command[i] !== "'"; i++) {
        if (command[i] === '\\' && i + 1 < command.length) {
          const esc = command[++i];
          word += esc === 'n' ? '\n' : esc === 't' ? '\t' : esc;
        } else {
          word += command[i];
        }
      }
      continue;
    }
    if (c === "'" || c === '"') {
      quote = c;
      started = true;
      quoted = true;
      continue;
    }
    if (c === '$' && command[i + 1] === '(') {
      started = true;
      const sub = extractParenSubstitution(command, i + 2);
      stage.nestedCommands.push(sub.body);
      word += '$(' + sub.body + ')';
      i = sub.end;
      continue;
    }
    if (c === '`') {
      started = true;
      const sub = extractBacktickSubstitution(command, i + 1);
      stage.nestedCommands.push(sub.body);
      word += '`' + sub.body + '`';
      i = sub.end;
      continue;
    }
    if (c === '<' || c === '>' || (c === '&' && command[i + 1] === '>')) {
      if (started && !quoted && c !== '&' && /^\d+$/.test(word) && !pendingRedirectOp) {
        word = '';
        started = false;
      } else {
        pushWord();
      }
      const op = REDIRECT_OPS.find((candidate) => command.startsWith(candidate, i))!;
      pendingRedirectOp = op;
      i += op.length - 1;
      continue;
    }
    if (c === '\n') {
      endStage(false);
      let pos = i + 1;
      for (const doc of heredocs.splice(0)) {
        let body = '';
        while (pos <= command.length) {
          const end = command.indexOf('\n', pos);
          const line = command.slice(pos, end < 0 ? command.length : end);
          pos = end < 0 ? command.length + 1 : end + 1;
          const cmp = doc.stripTabs ? line.replace(/^\t+/, '') : line;
          if (cmp === doc.delimiter) break;
          body += line + '\n';
          if (end < 0) break;
        }
        doc.target.stdin += body;
      }
      i = pos - 1;
      continue;
    }
    if (c === '(') {
      endStage(false);
      subshellDepth++;
      stage.subshellDepth = subshellDepth;
      continue;
    }
    if (c === ')') {
      endStage(false);
      subshellDepth = Math.max(0, subshellDepth - 1);
      stage.subshellDepth = subshellDepth;
      continue;
    }
    if (c === ';' || c === '&') {
      if (c === '&' && command[i + 1] === '&') i++;
      endStage(false);
      continue;
    }
    if (c === '|') {
      if (command[i + 1] === '|') {
        i++;
        endStage(false);
      } else {
        if (command[i + 1] === '&') i++;
        endStage(true);
      }
      continue;
    }
    if (/\s/.test(c)) {
      pushWord();
      continue;
    }
    word += c;
    started = true;
  }

  endStage(false);
  return rawPipelines.map((pipeline) => ({
    stages: pipeline.stages.map(finalizeStage),
    subshellDepth: pipeline.subshellDepth
  }));
}
