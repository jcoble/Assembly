const REMOTE_SCHEME = 'assembly-remote://';

export interface ParsedRemotePath {
  machine: string;
  path: string;
}

export function isRemoteWorkspacePath(raw: string): boolean {
  return raw.startsWith(REMOTE_SCHEME);
}

export function encodeRemoteWorkspacePath(machine: string, remotePath: string): string {
  const normalized = remotePath.startsWith('/') ? remotePath : `/${remotePath}`;
  return `${REMOTE_SCHEME}${encodeURIComponent(machine)}${normalized}`;
}

export function parseRemoteWorkspacePath(raw: string): ParsedRemotePath | null {
  if (!raw.startsWith(REMOTE_SCHEME)) return null;
  const rest = raw.slice(REMOTE_SCHEME.length);
  const slash = rest.indexOf('/');
  if (slash <= 0) return null;
  return {
    machine: decodeURIComponent(rest.slice(0, slash)),
    path: rest.slice(slash)
  };
}
