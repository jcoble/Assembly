import { isMachineConnected, type MachineSummary } from '@/entities/machine';

export const DEFAULT_REMOTE_PORT = '9797';
export const DEFAULT_REMOTE_TOKEN_FILE = '.config/assembly-host/env';

export interface RemoteMachineDraft {
  name: string;
  ssh: string;
  port: string;
  tokenFile: string;
}

export interface SaveMachinePayload {
  name: string;
  ssh: string;
  port?: number;
  tokenFile?: string;
}

export type SaveMachineArgsResult =
  | { ok: true; args: SaveMachinePayload }
  | { ok: false; error: string };

/**
 * Validates and builds `machines/set` arguments matching `desktop/src/features/settings/machine_edits.rs`.
 * Leaving port or token file empty omits the field so `.NET` `SavedMachine` defaults apply.
 */
export function buildSaveMachineArgs(
  draft: RemoteMachineDraft,
  existingNames: readonly string[],
  editingName: string | null
): SaveMachineArgsResult {
  const name = (editingName ?? draft.name).trim();
  if (!name) return { ok: false, error: 'Name the machine.' };
  if (name === 'local') {
    return { ok: false, error: '“local” is this Mac’s name; choose another.' };
  }
  if (!editingName && existingNames.includes(name)) {
    return { ok: false, error: `A machine named “${name}” already exists. Edit it instead.` };
  }

  const ssh = draft.ssh.trim();
  if (!ssh) return { ok: false, error: 'Enter an SSH destination (for example user@host or an SSH alias).' };

  const args: SaveMachinePayload = { name, ssh };

  const portText = draft.port.trim();
  if (portText) {
    if (!/^\d+$/.test(portText)) {
      return { ok: false, error: 'The port must be a number from 1 to 65535.' };
    }
    const parsedPort = Number(portText);
    if (!Number.isInteger(parsedPort) || parsedPort < 1 || parsedPort > 65535) {
      return { ok: false, error: 'The port must be a number from 1 to 65535.' };
    }
    args.port = parsedPort;
  }

  const tokenFile = draft.tokenFile.trim();
  if (tokenFile) {
    args.tokenFile = tokenFile;
  }

  return { ok: true, args };
}

export interface MachineStatusPresentation {
  tone: 'good' | 'attention' | 'bad' | 'neutral';
  chipLabel: string;
  detailLine: string;
}

/**
 * Formats a remote machine's live connection, backend commit, and update state from the `machines` topic
 * (mirrors `desktop/src/features/remote_install/updates.rs::row_status`).
 */
export function presentMachineStatus(machine: MachineSummary): MachineStatusPresentation {
  const connected = isMachineConnected(machine);
  const unchecked = machine.checked === false && !connected;

  let tone: MachineStatusPresentation['tone'];
  let chipLabel: string;
  let statusText: string;

  if (unchecked) {
    tone = 'neutral';
    chipLabel = 'Checking…';
    statusText = 'Checking…';
  } else if (connected && machine.reason) {
    tone = 'attention';
    chipLabel = 'Connected';
    statusText = machine.reason;
  } else if (connected) {
    tone = 'good';
    chipLabel = 'Connected';
    statusText = 'Connected';
  } else {
    tone = 'bad';
    chipLabel = 'Offline';
    statusText = machine.reason ? `Offline · ${machine.reason}` : 'Offline';
  }

  const parts: string[] = [machine.ssh?.trim() || 'Remote', statusText];

  if (machine.port && machine.port !== Number(DEFAULT_REMOTE_PORT)) {
    parts.push(`port ${machine.port}`);
  }

  if (connected && machine.backend?.commit) {
    const shortRemote = machine.backend.commit.slice(0, 7);
    if (machine.backend.differs && machine.backend.localCommit) {
      parts.push(`Backend ${shortRemote}, differs from this app’s ${machine.backend.localCommit.slice(0, 7)}`);
    } else {
      parts.push(`Backend ${shortRemote}, same as this app`);
    }
  }

  if (machine.cantUpdate) {
    parts.push(machine.cantUpdate);
  }

  const behind = (machine.updates ?? []).filter((item) => item.state === 'behind').map((item) => item.name);

  if (machine.updating) {
    const pct = typeof machine.updatePercent === 'number' ? ` (${machine.updatePercent}%)` : '';
    parts.push(`${machine.updateNote || 'Updating…'}${pct}`);
  } else if (machine.updateNote) {
    parts.push(machine.updateNote);
  } else if (connected) {
    if (behind.length > 0) {
      parts.push(`${behind.join(', ')} behind`);
    } else if ((machine.updates ?? []).length > 0) {
      const unread = (machine.updates ?? [])
        .filter((item) => item.state === 'unknown')
        .map((item) => item.name);
      parts.push(unread.length > 0 ? `Couldn’t read ${unread.join(', ')}` : 'Up to date');
    }
  }

  return {
    tone,
    chipLabel,
    detailLine: parts.join(' · ')
  };
}

/** True when a saved remote failed to answer and can have the Assembly backend installed over SSH. */
export function canInstallRemoteBackend(machine: MachineSummary): boolean {
  return Boolean(machine.name && machine.checked && !isMachineConnected(machine) && !machine.cantUpdate);
}

/** True when a connected remote has backend/adapter/CLI updates behind what this app expects. */
export function hasRemoteUpdatesBehind(machine: MachineSummary): boolean {
  return Boolean(
    isMachineConnected(machine) &&
      !machine.cantUpdate &&
      (machine.updates ?? []).some((item) => item.state === 'behind')
  );
}
