/**
 * Tracks the active session ID for an always-mounted workbench shell owner
 * (`WorkbenchScreen`) so any inspected folder override is cleared on session switch
 * even when `OtherProjectPicker` is unmounted (e.g. right panel on Terminal/Worktrees
 * or collapsed).
 */

export interface SessionOverrideInvalidator {
  sync(selectedSessionId: string | null): boolean;
}

export function createSessionOverrideInvalidator(
  initialSessionId: string | null,
  onClearOverride: () => void
): SessionOverrideInvalidator {
  let previousSessionId = initialSessionId;
  return {
    sync(selectedSessionId: string | null): boolean {
      if (selectedSessionId === previousSessionId) return false;
      previousSessionId = selectedSessionId;
      onClearOverride();
      return true;
    }
  };
}
