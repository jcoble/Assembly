import { STORAGE_WRITE_FAILED_MESSAGE } from './projectActionDefinitions.ts';

export interface ProjectActionPersistenceDeps {
  write: () => Promise<void>;
  isAbortError: (error: unknown) => boolean;
  getNotice: () => string | null;
  setNotice: (notice: string | null) => void;
}

/**
 * Persists one project-actions preference payload (`projectActions` or `projectActionRuns`).
 *
 * Overlapping `preferences/set` calls on the same key abort the superseded older request;
 * ignoring that abort prevents a false storage-error banner or rolling back newer state, and a
 * subsequent successful write clears any stale storage-error notice.
 */
export async function persistProjectActionPreference(
  deps: ProjectActionPersistenceDeps
): Promise<boolean> {
  try {
    await deps.write();
    if (deps.getNotice() === STORAGE_WRITE_FAILED_MESSAGE) {
      deps.setNotice(null);
    }
    return true;
  } catch (error) {
    if (deps.isAbortError(error)) {
      return true;
    }
    deps.setNotice(STORAGE_WRITE_FAILED_MESSAGE);
    return false;
  }
}
