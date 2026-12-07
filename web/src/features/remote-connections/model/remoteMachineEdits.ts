import type { MachineSummary } from '@/entities/machine';
import type { SshHostDto } from '@/shared/api';
import { isMachineConnected } from '../../../entities/machine/model/machineSummary.ts';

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

export interface ExistingRemoteMachine {
  name: string;
  ssh?: string | null;
  port?: number | null;
  tokenFile?: string | null;
}

export type SaveMachineArgsResult =
  | { ok: true; args: SaveMachinePayload }
  | { ok: false; error: string };

/**
 * Validates and builds `machines/set` arguments matching `desktop/src/features/settings/machine_edits.rs`.
 * Leaving port or token file empty omits the field so `.NET` `SavedMachine` defaults apply.
 * Rejects duplicate `(ssh, port)` targets across distinct saved machines.
 */
export function buildSaveMachineArgs(
  draft: RemoteMachineDraft,
  existingMachines: readonly (string | ExistingRemoteMachine)[],
  editingName: string | null
): SaveMachineArgsResult {
  const name = (editingName ?? draft.name).trim();
  if (!name) return { ok: false, error: 'Name the machine.' };
  if (name === 'local') {
    return { ok: false, error: '“local” is reserved for the local computer; choose another.' };
  }
  const existingNames = existingMachines.map((entry) => (typeof entry === 'string' ? entry : entry.name));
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

  const effectivePort = args.port ?? Number(DEFAULT_REMOTE_PORT);
  const normalizedSsh = ssh.toLowerCase();
  for (const entry of existingMachines) {
    if (typeof entry === 'string') continue;
    if (entry.name === name || (editingName && entry.name === editingName)) continue;
    const otherSsh = (entry.ssh ?? '').trim().toLowerCase();
    const otherPort = entry.port ?? Number(DEFAULT_REMOTE_PORT);
    if (otherSsh && otherSsh === normalizedSsh && otherPort === effectivePort) {
      return {
        ok: false,
        error: `A remote machine for '${ssh}' on port ${effectivePort} is already saved as '${entry.name}'.`
      };
    }
  }

  const tokenFile = draft.tokenFile.trim();
  if (tokenFile) {
    args.tokenFile = tokenFile;
  }

  return { ok: true, args };
}

export function isHostNotInstalled(machine: MachineSummary): boolean {
  return !isMachineConnected(machine) && machine.reasonCode === 'host_not_installed';
}

export interface MachineStatusNotice {
  about: string | null;
  text: string;
  kind: 'info' | 'install_started' | 'update_started';
}

export interface MachineUpdateSnapshot {
  updating: boolean;
  updateNote: string | null;
}

/**
 * True when a transient local row notice (such as "Started installing Assembly on ...") has been
 * superseded by backend progress/failure/completion state and must be cleared immediately.
 */
export function shouldClearMachineStatusNotice(
  notice: MachineStatusNotice | null,
  machine: MachineSummary,
  previous: MachineUpdateSnapshot | undefined
): boolean {
  if (!notice || notice.about !== machine.name) return false;
  const curUpdating = Boolean(machine.updating);
  const curNote = machine.updateNote ?? null;
  const finishedUpdating = previous?.updating === true && !curUpdating;
  const noteAppearedOrChanged = previous !== undefined && previous.updateNote !== curNote && Boolean(curNote);
  const staleStarted =
    (notice.kind === 'install_started' || notice.kind === 'update_started') &&
    !curUpdating &&
    (Boolean(curNote) || Boolean(machine.updateErrorReason) || isMachineConnected(machine));
  return finishedUpdating || noteAppearedOrChanged || staleStarted;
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
  } else if (machine.reasonCode === 'host_not_installed') {
    tone = 'attention';
    chipLabel = 'Not installed';
    statusText = machine.reason || 'Assembly host isn’t installed yet';
  } else {
    tone = 'bad';
    chipLabel = 'Offline';
    statusText = machine.reason ? `Offline · ${machine.reason}` : 'Offline';
  }

  const parts: string[] = [machine.ssh?.trim() || 'Remote', statusText];

  if (machine.port && machine.port !== Number(DEFAULT_REMOTE_PORT)) {
    parts.push(`port ${machine.port}`);
  }

  const behindItems = (machine.updates ?? []).filter((item) => item.state === 'behind');
  const backendBehind = behindItems.find((item) => item.kind === 'backend');
  const toolBehind = behindItems.filter((item) => item.kind !== 'backend');

  if (connected && machine.backend) {
    const remoteVersion = machine.backend.version?.trim();
    const localVersion = machine.backend.localVersion?.trim();
    if (remoteVersion) {
      if (backendBehind?.wanted) {
        parts.push(`Backend ${remoteVersion} → ${backendBehind.wanted}`);
      } else if (localVersion && remoteVersion !== localVersion) {
        parts.push(`Backend ${remoteVersion} (this app is ${localVersion})`);
      } else {
        parts.push(`Backend ${remoteVersion}`);
      }
    } else if (machine.backend.commit) {
      const shortRemote = machine.backend.commit.slice(0, 7);
      if (machine.backend.differs && machine.backend.localCommit) {
        parts.push(`Backend ${shortRemote} (differs from ${machine.backend.localCommit.slice(0, 7)})`);
      } else {
        parts.push(`Backend ${shortRemote}`);
      }
    }
  }

  if (machine.cantUpdate) {
    parts.push(machine.cantUpdate);
  }

  if (machine.updating) {
    const pct = typeof machine.updatePercent === 'number' ? ` (${machine.updatePercent}%)` : '';
    parts.push(`${machine.updateNote || 'Updating…'}${pct}`);
  } else if (machine.updateNote) {
    parts.push(machine.updateNote);
  } else if (connected) {
    if (toolBehind.length > 0) {
      const labels = toolBehind.map((item) => {
        const clean = item.name
          .replace(/-agent-acp$/i, '')
          .replace(/-acp$/i, '')
          .replace(/[-_]+/g, ' ')
          .replace(/\b\w/g, (c) => c.toUpperCase());
        return item.kind === 'cli' ? `${clean} CLI` : `${clean} adapter`;
      });
      parts.push(`Update available: ${labels.join(', ')}`);
    } else if (!backendBehind && (machine.updates ?? []).length > 0) {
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

/** Crisp action label matching what is actually behind on a connected remote. */
export function remoteUpdateButtonLabel(machine: MachineSummary): string {
  const behind = (machine.updates ?? []).filter((item) => item.state === 'behind');
  const hasBackend = behind.some((item) => item.kind === 'backend');
  const hasTools = behind.some((item) => item.kind !== 'backend');
  if (hasBackend && hasTools) return 'Update all';
  if (hasBackend) return 'Update backend';
  return 'Update tools';
}

export function filterSshHostSuggestions(
  hosts: readonly SshHostDto[],
  queryText: string,
  limit = 9
): SshHostDto[] {
  const query = queryText.trim().toLowerCase();
  const matched = query
    ? hosts.filter(
        (entry) =>
          entry.host.toLowerCase().includes(query) ||
          (entry.hostName ?? '').toLowerCase().includes(query)
      )
    : [...hosts];
  return matched.slice(0, limit);
}

export function createInitialAddMachineDraft(
  editingName: string | null,
  existing: ExistingRemoteMachine | null
): RemoteMachineDraft {
  if (editingName) {
    return {
      name: editingName,
      ssh: existing?.ssh ?? '',
      port: existing?.port ? String(existing.port) : '',
      tokenFile: existing?.tokenFile ?? ''
    };
  }
  return { name: '', ssh: '', port: '', tokenFile: '' };
}
