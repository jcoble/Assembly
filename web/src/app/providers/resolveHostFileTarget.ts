/**
 * Pure resolution of a native GPUIKit `openFile` / `openGitHistory` host event into a `WorkbenchTarget`.
 *
 * Preserves the resolved remote `checkoutRoot` pushed by `HybridFilesPane` (from local `files/owner` lookup)
 * whenever the mirrored local `session_info` row has `checkoutRoot: null`, so remote Code Editor tabs and
 * Git File History open with a valid checkout root instead of showing "No file open".
 */
import type { WorkbenchTarget } from '@/shared/routing';

export interface HostFileTargetArgs {
  sessionId: string | null;
  machine: string | null;
  checkoutRoot: string | null;
  folderViewId?: string | null;
}

export interface HostFileSelectedSession {
  machine?: string | null;
  projectId?: string | null;
  checkoutRoot?: string | null;
  root?: string | null;
}

function decodeHexUtf8(hex: string): string | null {
  if (hex.length % 2 !== 0 || !/^[0-9a-f]+$/i.test(hex)) return null;
  const bytes = new Uint8Array(hex.length / 2);
  for (let i = 0; i < bytes.length; i += 1) {
    bytes[i] = Number.parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return new TextDecoder().decode(bytes);
}

export function resolveHostFileTarget(
  args: HostFileTargetArgs,
  inspected: WorkbenchTarget | null,
  selected: HostFileSelectedSession | null
): WorkbenchTarget | null {
  if (args.folderViewId) {
    const parts = args.folderViewId.split(':');
    if (parts.length === 3 && parts[0] === 'view') {
      const projectId = decodeHexUtf8(parts[1]);
      const folder = decodeHexUtf8(parts[2]);
      if (projectId && folder) {
        if (
          inspected?.kind === 'folder-view' &&
          inspected.projectId === projectId &&
          inspected.folder === folder &&
          (!args.machine || inspected.machine === args.machine)
        ) {
          return inspected;
        }
        return {
          kind: 'folder-view',
          machine: args.machine || 'local',
          projectId,
          folder
        };
      }
    }
    return inspected;
  }
  if (args.sessionId) {
    if (inspected?.kind === 'session' && inspected.sessionId === args.sessionId) {
      const checkoutRoot = inspected.checkoutRoot || args.checkoutRoot || null;
      return checkoutRoot === inspected.checkoutRoot
        ? inspected
        : { ...inspected, checkoutRoot };
    }
    return {
      kind: 'session',
      machine: args.machine || selected?.machine || 'local',
      sessionId: args.sessionId,
      projectId: selected?.projectId ?? null,
      checkoutRoot: args.checkoutRoot || selected?.checkoutRoot || selected?.root || null
    };
  }
  return inspected;
}
