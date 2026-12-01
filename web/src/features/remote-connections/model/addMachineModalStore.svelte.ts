/**
 * Singleton UI state for the centered Add Remote Machine (auto-SSH quick-pick) modal,
 * callable from both Settings → Connections and the top-left Capsule popover.
 */

class AddMachineModalStore {
  isOpen = $state(false);
  editingName = $state<string | null>(null);

  open(editingName?: string | null): void {
    this.editingName = editingName ?? null;
    this.isOpen = true;
  }

  close(): void {
    this.isOpen = false;
    this.editingName = null;
  }
}

export const addMachineModalStore = new AddMachineModalStore();
