/** Normalizes a machine name so local/blank always maps to `null` and remote machines stay trimmed. */
export function normalizeProjectActionMachine(machine: string | null | undefined): string | null {
  const clean = (machine ?? '').trim();
  return clean && clean !== 'local' ? clean : null;
}

/**
 * Resolves the active context machine for Project Actions.
 *
 * When an inspected target exists (for example, a local `folder-view` opened through
 * `OtherProjectPicker` while a remote session stays selected), `target.machine` always wins
 * (`'local'` normalizes to `null`). Only when no target is present does it fall back to
 * `selectedSession.machine`.
 */
export function resolveProjectActionContextMachine(
  target: { machine?: string | null } | null | undefined,
  selectedSession: { machine?: string | null } | null | undefined
): string | null {
  if (target) {
    return normalizeProjectActionMachine(target.machine);
  }
  return normalizeProjectActionMachine(selectedSession?.machine);
}

/**
 * Resolves the execution and discovery machine for a saved Project Action definition strictly from
 * its persisted `definition.machine` identity: omitted/`null`/`'local'` always targets the local
 * machine and never infers remote ownership from the currently active workspace path.
 */
export function resolveProjectActionDefinitionMachine(
  definition: { machine?: string | null }
): string | null {
  return normalizeProjectActionMachine(definition.machine);
}
