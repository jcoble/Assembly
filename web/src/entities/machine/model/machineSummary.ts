import type { MachineDto } from '@/shared/api';
import { getLocalMachineLabel } from '../../../shared/lib/localMachineLabel.ts';

export type MachineSummary = MachineDto;

export function isMachineConnected(machine: MachineSummary): boolean {
  return Boolean(
    machine.reachable ||
      machine.connected ||
      machine.local ||
      machine.kind === 'local' ||
      machine.status === 'connected'
  );
}

export function machineChipLabel(
  machine: string,
  localLabel = getLocalMachineLabel()
): string {
  return machine === 'local' ? localLabel : machine;
}
