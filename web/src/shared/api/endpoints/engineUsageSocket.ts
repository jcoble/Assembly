import { socketClient } from '../socket/socketClient';

export interface EngineUsageTotalsDto {
  inputTokens?: number | null;
  outputTokens?: number | null;
  cachedTokens?: number | null;
  costNanodollars?: number | null;
  toolDurationMs?: number | null;
  turnDurationMs?: number | null;
  toolCalls?: number;
  mcpCalls?: number;
}

export async function fetchEngineUsage(
  args: { entityKind: string; entityId: string; machine?: string },
  options: { signal?: AbortSignal; key?: string } = {}
): Promise<EngineUsageTotalsDto> {
  return await socketClient.call<EngineUsageTotalsDto>('engine', 'usage', args, options);
}
