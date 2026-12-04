/**
 * Singleton UI request store for the unified Project Setup modal (`ProjectSetupDialog`).
 * Lives in `entities/project` so any feature or page (Rail, Projects, Right Panel, Native IPC)
 * can request project creation or folder picking without cross-feature FSD imports.
 */

export type ProjectSetupSource = 'rail' | 'composer' | 'projects' | 'right-panel' | 'command_palette';
export type ProjectSetupTab = 'existing' | 'new' | 'clone';
export type ProjectSetupCreated = { id: string; machine: string; title: string; rootPath: string };

export type ProjectSetupRequest =
  | {
      mode: 'setup';
      source: ProjectSetupSource;
      initialTab?: ProjectSetupTab;
      machine?: string | null;
      initialPath?: string | null;
      onCreated?: (project: ProjectSetupCreated) => void;
    }
  | {
      mode: 'pickFolder';
      source: ProjectSetupSource;
      machine: string;
      initialPath: string;
      title?: string;
      confirmLabel?: string;
      onPicked: (path: string) => void | Promise<void>;
    };

class ProjectSetupRequestStore {
  #current = $state<ProjectSetupRequest | null>(null);

  get current(): ProjectSetupRequest | null {
    return this.#current;
  }

  openSetup(request: Omit<Extract<ProjectSetupRequest, { mode: 'setup' }>, 'mode'>): void {
    this.#current = { mode: 'setup', ...request };
  }

  openFolderPicker(request: Omit<Extract<ProjectSetupRequest, { mode: 'pickFolder' }>, 'mode'>): void {
    this.#current = { mode: 'pickFolder', ...request };
  }

  close(): void {
    this.#current = null;
  }
}

export const projectSetupRequestStore = new ProjectSetupRequestStore();
