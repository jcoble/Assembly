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

export function isRemoteMachine(machine: MachineSummary): boolean {
  return (
    !machine.local &&
    machine.kind !== 'local' &&
    machine.name.trim().length > 0 &&
    machine.name !== 'local'
  );
}

export function connectedRemoteMachineNames(machines: readonly MachineSummary[]): string[] {
  const names: string[] = [];
  for (const machine of machines) {
    if (isRemoteMachine(machine) && isMachineConnected(machine)) {
      names.push(machine.name.trim());
    }
  }
  return names;
}

export function machineChipLabel(
  machine: string,
  localLabel = getLocalMachineLabel()
): string {
  return machine === 'local' ? localLabel : machine;
}
