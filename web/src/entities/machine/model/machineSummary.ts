import type { MachineDto } from '@/shared/api';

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

export function machineChipLabel(machine: string): string {
  return machine === 'local' ? 'This Mac' : machine;
}
