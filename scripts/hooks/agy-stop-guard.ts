#!/usr/bin/env node
// Antigravity Stop hook (.agents/hooks.json): ensures newly created Notion tasks have their
// [TSK-XXXX] - <Title> stamp and non-empty body completed before the turn ends cleanly.
// Allows immediately on non-NO_TOOL_CALL stops, continuation turns, or active background work.
import { pathToFileURL } from 'node:url';
import { readGuardState } from './agy-guard-state.ts';

export interface StopHookPayload {
  conversationId?: string;
  executionNum?: number;
  terminationReason?: string;
  error?: string;
  fullyIdle?: boolean;
  continuationActive?: boolean;
  cwd?: string;
  workspacePaths?: string[];
}

export interface StopHookOutput {
  decision?: 'continue';
  reason?: string;
}

export interface StopGuardOptions {
  stateDir?: string;
}

export function evaluateStopGuard(
  payload: StopHookPayload,
  options: StopGuardOptions = {}
): StopHookOutput {
  if (
    payload.terminationReason !== 'NO_TOOL_CALL' ||
    payload.continuationActive === true ||
    payload.fullyIdle !== true
  ) {
    return {};
  }

  const conversationId = payload.conversationId?.trim();
  if (!conversationId) return {};

  const state = readGuardState(conversationId, options.stateDir);
  const needsStamp = state.pendingTaskStamp === true;
  const needsBody = state.pendingTaskBody === true;
  if (!needsStamp && !needsBody) return {};

  if (needsStamp && needsBody) {
    return {
      decision: 'continue',
      reason:
        'A Notion task was created in this conversation but still needs: (1) title stamped as `[TSK-XXXX] - <Title>` via API-patch-page or notion-update-page, and (2) its body populated via API-update-page-markdown or API-patch-block-children. Finish both before stopping.'
    };
  }
  if (needsStamp) {
    return {
      decision: 'continue',
      reason:
        'A Notion task was created in this conversation without a `[TSK-XXXX] - <Title>` title prefix. Stamp the assigned Task ID into the Notion page title via API-patch-page or notion-update-page before stopping.'
    };
  }
  return {
    decision: 'continue',
    reason:
      'A Notion task was created in this conversation with an empty body. Populate the Notion task body via API-update-page-markdown or API-patch-block-children before stopping.'
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let raw = '';
  for await (const chunk of process.stdin) raw += chunk;
  try {
    const payload = raw.trim() ? (JSON.parse(raw) as StopHookPayload) : {};
    process.stdout.write(JSON.stringify(evaluateStopGuard(payload)) + '\n');
  } catch {
    process.stdout.write('{}\n');
  }
}
