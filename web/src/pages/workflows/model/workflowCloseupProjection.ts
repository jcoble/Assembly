/**
 * The stage close-up of a review group or the proof step.
 */
import { encodeRemoteWorkspacePath } from '@/shared/lib';
import type { WorkflowNodeRunRecord, WorkflowRunRecord } from './workflowRecords';

export interface WorkflowReviewReport {
  attemptId: string;
  report: unknown;
  atMs: number;
}

export interface WorkflowCloseupFinding {
  severity: string | null;
  location: string | null;
  text: string;
}

export interface WorkflowCloseupRound {
  round: number;
  verdict: string | null;
  findings: WorkflowCloseupFinding[];
  atMs: number | null;
}

export interface WorkflowCloseupReviewer {
  nodeId: string;
  title: string;
  rounds: WorkflowCloseupRound[];
}

export interface WorkflowCloseupDecision {
  step: string;
  decision: string;
  by: string;
  why: string | null;
  reply: string | null;
}

type StepDefinition = { id: string; title?: string; step?: Record<string, unknown> };

const definitions = (run: WorkflowRunRecord): StepDefinition[] => run.definition.nodes as StepDefinition[];
const reviewOf = (definition: StepDefinition | undefined): string | null => {
  const of = (definition?.step?.review as { of?: unknown } | undefined)?.of;
  return typeof of === 'string' ? of : null;
};

export function workflowCloseupKind(run: WorkflowRunRecord, nodeId: string): 'review' | 'proof' | null {
  const definition = definitions(run).find((item) => item.id === nodeId);
  if (!definition) return null;
  if (reviewOf(definition)) return 'review';
  return nodeId === 'proof' ? 'proof' : null;
}

export function workflowReviewGroup(run: WorkflowRunRecord, nodeId: string): string[] {
  const target = reviewOf(definitions(run).find((item) => item.id === nodeId));
  return target ? definitions(run).filter((item) => reviewOf(item) === target).map((item) => item.id) : [];
}

export function parseWorkflowFinding(raw: unknown): WorkflowCloseupFinding {
  const typed = raw as { severity?: unknown; path_line?: unknown; text?: unknown } | null;
  if (typeof typed?.text === 'string' && typeof typed.path_line === 'string') {
    return {
      severity: typeof typed.severity === 'string' ? typed.severity : null,
      location: typed.path_line,
      text: typed.text
    };
  }
  let text = typeof raw === 'string' ? raw : JSON.stringify(raw);
  const tag = /^\[([^\]]+)\]\s*/.exec(text);
  if (tag) text = text.slice(tag[0].length);
  const place = /^(\S*[/.]\S*?(?: \([^)]*\))?)(?::| —)\s+/.exec(text);
  return {
    severity: tag?.[1] ?? null,
    location: place?.[1] ?? null,
    text: place ? text.slice(place[0].length) : text
  };
}

export function workflowReviewRounds(
  run: WorkflowRunRecord,
  nodeIds: string[],
  reports: WorkflowReviewReport[]
): WorkflowCloseupReviewer[] {
  return nodeIds.map((nodeId) => {
    const prefix = `${run.id}:${nodeId}:`;
    const rounds: WorkflowCloseupRound[] = reports
      .filter((item) => item.attemptId.startsWith(prefix))
      .map((item) => {
        const report = (item.report ?? {}) as { verdict?: unknown; findings?: unknown };
        return {
          round: Number(item.attemptId.slice(prefix.length)),
          verdict: typeof report.verdict === 'string' ? report.verdict : null,
          findings: Array.isArray(report.findings) ? report.findings.map(parseWorkflowFinding) : [],
          atMs: item.atMs
        };
      });
    const node = run.nodes.find((item) => item.nodeId === nodeId);
    if (node?.startedAtMs && !rounds.some((round) => round.round === node.attempt)) {
      rounds.push({ round: node.attempt, verdict: null, findings: [], atMs: null });
    }
    return { nodeId, title: definitions(run).find((item) => item.id === nodeId)?.title || nodeId, rounds };
  });
}

export function workflowCapDecisions(run: WorkflowRunRecord, nodeIds: string[]): WorkflowCloseupDecision[] {
  const answers = (run.inputSnapshot as { answers?: Partial<WorkflowCloseupDecision>[] } | null)?.answers ?? [];
  return answers
    .filter((answer) => nodeIds.includes(answer.step ?? ''))
    .map((answer) => ({
      step: answer.step ?? '',
      decision: answer.decision ?? '',
      by: answer.by ?? 'owner',
      why: answer.why ?? null,
      reply: answer.reply ?? null
    }));
}

export function workflowProofEvidence(
  run: WorkflowRunRecord,
  node: WorkflowNodeRunRecord
): { summary: string; files: string[] } {
  const output = (node.structuredOutput ?? {}) as { summary?: unknown; files?: unknown };
  const cwd = (run.inputSnapshot as { cwd?: string } | null)?.cwd ?? '';
  const files = Array.isArray(output.files) ? output.files.map(String) : [];
  return {
    summary: typeof output.summary === 'string' ? output.summary : '',
    files: files.map((file) => (file.startsWith('/') || !cwd ? file : `${cwd}/${file}`))
  };
}

export function workflowProofImagePaths(files: string[], machine: string | null): string[] {
  const images = files.filter((file) => /\.(png|jpe?g|gif|webp)$/i.test(file) && file.startsWith('/'));
  return machine ? images.map((file) => encodeRemoteWorkspacePath(machine, file)) : images;
}
