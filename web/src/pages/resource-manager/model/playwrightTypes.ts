export interface PlaywrightProcessInfo {
  pid: number;
  pgid: number;
  name?: string | null;
  label?: string | null;
  elapsed?: string | null;
  command?: string | null;
  args?: string | null;
}

export interface PlaywrightSessionInfo {
  pgid: number;
  label?: string | null;
  pids?: number[];
  processes?: PlaywrightProcessInfo[];
}

export interface PlaywrightCleanupFailure {
  pgid?: number;
  pid?: number;
  message: string;
}

export interface PlaywrightCleanupResult {
  terminatedPgids: number[];
  terminatedPids: number[];
  failedPgids: PlaywrightCleanupFailure[];
}
