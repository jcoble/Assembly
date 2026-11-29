/**
 * assistanceSocket.ts — typed `backendGap()` endpoints for structured assistance
 * generation and backend proposal feeds until `.NET` RPCs exist.
 */
import { backendGap } from '@/shared/api';
import type {
  AssistanceStructuredOutputRequest,
  AssistanceStructuredOutputResponse
} from '../model/assistanceService.ts';
import type { AssistanceProposal } from '../model/assistanceTypes.ts';

export async function requestStructuredAssistance(
  _request: AssistanceStructuredOutputRequest,
  _signal?: AbortSignal
): Promise<AssistanceStructuredOutputResponse> {
  return backendGap(
    'assistance',
    'requestStructuredOutput',
    'shell/assistance/assistanceService.ts'
  );
}

export async function fetchAssistanceFeed(
  _ownedId: string | null,
  _signal?: AbortSignal
): Promise<AssistanceProposal[]> {
  return backendGap('assistance', 'readFeed', 'shell/assistance/assistanceService.ts');
}
