import { isSocketAbort, resolveSessionSource, subscribeMachines } from '@/shared/api';
import { isMachineConnected, type MachineSummary } from './machineSummary';

class MachineDirectoryStore {
  #byName = $state.raw<Map<string, MachineSummary>>(new Map());
  #engineByName = $state.raw<Record<string, string>>({});
  error = $state<string | null>(null);
  #refCount = 0;
  #unsub: (() => void) | null = null;
  #resolving = new Map<string, AbortController>();

  get list(): MachineSummary[] {
    return [...this.#byName.values()];
  }

  get connected(): MachineSummary[] {
    return this.list.filter(isMachineConnected);
  }

  get engineByName(): Readonly<Record<string, string>> {
    return this.#engineByName;
  }

  engineIdFor(name: string): string | null {
    const machine = this.#byName.get(name);
    if (machine && !isMachineConnected(machine)) return null;
    return machine?.engine || this.#engineByName[name] || null;
  }

  getByName(name: string): MachineSummary | null {
    return this.#byName.get(name) ?? null;
  }

  #syncEngineResolutions(machines: Map<string, MachineSummary>): void {
    const activeNames = new Set<string>();
    let changed = false;
    const nextEngines: Record<string, string> = { ...this.#engineByName };

    for (const [key, machine] of machines.entries()) {
      const isLocal = Boolean(machine.local) || machine.kind === 'local' || !machine.name;
      if (isLocal || !machine.name) continue;
      if (!isMachineConnected(machine)) continue;
      activeNames.add(machine.name);
      if (machine.engine && nextEngines[machine.name] !== machine.engine) {
        nextEngines[machine.name] = machine.engine;
        changed = true;
      } else if (!nextEngines[machine.name] && !this.#resolving.has(machine.name)) {
        void this.#resolveRemoteEngine(machine.name, key);
      }
    }

    for (const name of Object.keys(nextEngines)) {
      if (!activeNames.has(name)) {
        delete nextEngines[name];
        changed = true;
      }
    }
    for (const [name, controller] of this.#resolving.entries()) {
      if (!activeNames.has(name)) {
        controller.abort();
        this.#resolving.delete(name);
      }
    }
    if (changed) {
      this.#engineByName = nextEngines;
    }
  }

  async #resolveRemoteEngine(machineName: string, key: string): Promise<void> {
    const controller = new AbortController();
    this.#resolving.set(machineName, controller);
    try {
      const resolved = await resolveSessionSource(machineName, {
        signal: controller.signal,
        key: `machines:engine:${machineName}`
      });
      if (controller.signal.aborted) return;
      const current = this.#byName.get(key) ?? this.#byName.get(machineName);
      if (!current || !isMachineConnected(current)) return;
      if (resolved.machine) {
        this.#engineByName = { ...this.#engineByName, [machineName]: resolved.machine };
      }
    } catch (error) {
      if (!controller.signal.aborted && !isSocketAbort(error)) {
        // Remote may still be warming its mirror; next machine topic change retries naturally.
      }
    } finally {
      if (this.#resolving.get(machineName) === controller) {
        this.#resolving.delete(machineName);
      }
    }
  }

  acquire(): () => void {
    this.#refCount += 1;
    if (this.#refCount === 1) {
      this.#unsub = subscribeMachines((event) => {
        if (event.type === 'state') {
          const next = new Map<string, MachineSummary>();
          for (const entry of event.items) {
            if (entry.item) next.set(entry.key || entry.item.name, entry.item);
          }
          this.#byName = next;
          this.error = null;
          this.#syncEngineResolutions(next);
        } else if (event.type === 'change') {
          const next = new Map(this.#byName);
          if (event.item === null || event.item === undefined) {
            next.delete(event.key);
          } else {
            next.set(event.key || event.item.name, event.item);
          }
          this.#byName = next;
          this.#syncEngineResolutions(next);
        } else if (event.type === 'error') {
          this.error = event.message;
        }
      });
    }
    let released = false;
    return () => {
      if (released) return;
      released = true;
      this.#refCount = Math.max(0, this.#refCount - 1);
      if (this.#refCount === 0) {
        this.#unsub?.();
        this.#unsub = null;
        for (const controller of this.#resolving.values()) {
          controller.abort();
        }
        this.#resolving.clear();
      }
    };
  }
}

export const machineDirectoryStore = new MachineDirectoryStore();
