export type WorkbenchTarget =
  | {
      kind: 'session';
      machine: string;
      sessionId: string;
      projectId: string | null;
      checkoutRoot: string | null;
    }
  | {
      kind: 'folder-view';
      machine: string;
      projectId: string;
      folder: string;
    };

export interface WorkspaceSnapshotKey {
  machine: string;
  sessionId: string;
  checkoutRoot: string;
}

const utf8 = new TextEncoder();

function toLowerHexUtf8(value: string): string {
  const bytes = utf8.encode(value);
  let out = '';
  for (let i = 0; i < bytes.length; i += 1) {
    out += bytes[i].toString(16).padStart(2, '0');
  }
  return out;
}

/** Byte-exact port of .NET FolderView.Id(projectId, folder). */
export function folderViewId(projectId: string, folder: string): string {
  return `view:${toLowerHexUtf8(projectId)}:${toLowerHexUtf8(folder)}`;
}

/** Value passed as session in files/* and git/* RPCs. */
export function workbenchTargetSessionField(target: WorkbenchTarget): string {
  return target.kind === 'session'
    ? target.sessionId
    : folderViewId(target.projectId, target.folder);
}

/** Checkout-aware key for open documents, tabs, and retained per-target page state. */
export function workbenchTargetKey(target: WorkbenchTarget): string {
  if (target.kind === 'session') {
    return `session/${target.machine}/${target.sessionId}/${target.checkoutRoot ?? '-'}`;
  }
  return `folder-view/${target.machine}/${target.projectId}/${target.folder}`;
}

/** Persisted workspace snapshot key, or null for folder-views / unmaterialized checkouts. */
export function workbenchTargetWorkspaceKey(target: WorkbenchTarget): WorkspaceSnapshotKey | null {
  if (target.kind !== 'session' || !target.checkoutRoot) return null;
  return {
    machine: target.machine,
    sessionId: target.sessionId,
    checkoutRoot: target.checkoutRoot
  };
}
