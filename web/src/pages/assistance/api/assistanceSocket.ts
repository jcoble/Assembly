/**
 * assistanceSocket.ts — live `.NET` WebSocket RPCs (`assistance/*`) for structured
 * assistance generation and proposal feed history.
 */
import { socketClient } from '@/shared/api';
import type {
  AssistanceStructuredOutputRequest,
  AssistanceStructuredOutputResponse
} from '../model/assistanceService.ts';
import type { AssistanceProposal } from '../model/assistanceTypes.ts';

export async function requestStructuredAssistance(
  request: AssistanceStructuredOutputRequest,
  signal?: AbortSignal
): Promise<AssistanceStructuredOutputResponse> {
  return await socketClient.call<AssistanceStructuredOutputResponse>(
    'assistance',
    'requestStructuredOutput',
    {
      requestId: request.requestId,
      recipeId: request.recipeId,
      recipeVersion: request.recipeVersion,
      context: request.context
    },
    { signal, key: `assistance:request:${request.requestId}` }
  );
}

export async function fetchAssistanceFeed(
  ownedId: string | null,
  signal?: AbortSignal
): Promise<AssistanceProposal[]> {
  return await socketClient.call<AssistanceProposal[]>(
    'assistance',
    'readFeed',
    { ownedId },
    { signal, key: `assistance:feed:${ownedId ?? 'all'}` }
  );
}
