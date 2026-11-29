import { socketClient } from '../socket/socketClient';

export interface EngineWindowCommandArgs {
  commandId: string;
  entityId: string;
  expectedVersion: number;
  epoch: number;
  command: Record<string, unknown>;
  machine?: string;
  surface?: 'rail' | 'board';
}

export interface EngineCommandResultDto {
  applied: boolean;
  late?: boolean;
  error?: string | null;
  version?: number;
  seq?: number;
  epoch?: number;
}

export async function sendEngineCommand(
  args: EngineWindowCommandArgs,
  options: { signal?: AbortSignal } = {}
): Promise<EngineCommandResultDto> {
  return await socketClient.call<EngineCommandResultDto>('engine', 'command', { ...args }, options);
}

export async function fetchEngineMachine(options: { signal?: AbortSignal } = {}): Promise<{ machine: string; through: number }> {
  return await socketClient.call('engine', 'machine', {}, options);
}
