/**
 * Reactive form & async inspection controller for `ProjectSetupDialog`.
 * Owns all AbortScopes and `git/start` (`createProject`) handles so every in-flight RPC
 * cancels cleanly on input edits, machine switches, tab changes, or modal close.
 */

import {
  projectDirectoryStore,
  projectSetupRequestStore,
  type ProjectSetupCreated,
  type ProjectSetupRequest,
  type ProjectSetupTab
} from '@/entities/project';
import { isSocketAbort, type GitOperationHandle, type GitOperationStatusDto } from '@/shared/api';
import { createAbortScope, presentError } from '@/shared/lib';
import {
  addExistingProject,
  inspectProjectPath,
  pickNativeOsFolder,
  readRecentParent,
  startCreateProject,
  type InspectPathResponse
} from '../api/projectSetupSocket';
import {
  evaluateParentRepoGuard,
  normalizeFolderPath,
  sanitizeProjectFolderSlug,
  suggestProjectTitleFromPath,
  suggestProjectTitleFromUrl,
  validateProjectFolderName,
  type ParentRepoGuardState
} from './folderFilter';

export type InspectStatus = 'idle' | 'loading' | 'ready' | 'error';

export class ProjectSetupFormController {
  view = $state<'form' | 'picker'>('form');
  pickerTarget = $state<'existing' | 'parent' | 'standalone'>('existing');
  activeTab = $state<ProjectSetupTab>('existing');
  machine = $state('local');
  homeByMachine = $state<Record<string, string>>({});

  existingPath = $state('');
  existingTitle = $state('');
  existingTitleEdited = $state(false);
  existingInspectStatus = $state<InspectStatus>('idle');
  existingInspection = $state<InspectPathResponse | null>(null);
  existingInspectError = $state('');

  newName = $state('');
  initGit = $state(true);

  cloneUrl = $state('');
  cloneTitle = $state('');
  cloneTitleEdited = $state(false);

  parentPath = $state('');
  parentInspectStatus = $state<InspectStatus>('idle');
  parentInspection = $state<InspectPathResponse | null>(null);
  parentInspectError = $state('');

  submitting = $state(false);
  submitError = $state('');
  operationStatus = $state('');
  pickerError = $state('');

  readonly #recentScope = createAbortScope();
  readonly #existingInspectScope = createAbortScope();
  readonly #parentInspectScope = createAbortScope();
  readonly #submitScope = createAbortScope();
  #activeOperation: GitOperationHandle | null = null;

  get activeHome(): string {
    return this.homeByMachine[this.machine] ?? '';
  }

  get existingResolvedPath(): string {
    return normalizeFolderPath(this.existingPath, this.activeHome);
  }

  /** Uses the detected Git repo root when the user picks a nested subfolder inside a repository. */
  get existingSubmitPath(): string {
    const inspected = this.existingInspection?.inspection;
    if (inspected?.isGit && inspected.rootPath) {
      const normalizedRoot = normalizeFolderPath(inspected.rootPath);
      if (normalizedRoot && normalizedRoot !== this.existingResolvedPath) {
        return normalizedRoot;
      }
    }
    return this.existingResolvedPath;
  }

  get parentResolvedPath(): string {
    return normalizeFolderPath(this.parentPath, this.activeHome);
  }

  get parentGuard(): ParentRepoGuardState {
    return evaluateParentRepoGuard(this.parentInspection, this.parentResolvedPath);
  }

  get newNameError(): string | null {
    return validateProjectFolderName(this.newName);
  }

  get newFolderSlug(): string {
    return sanitizeProjectFolderSlug(this.newName);
  }

  get newFolderPreview(): string {
    const parent = this.parentResolvedPath;
    const slug = this.newFolderSlug;
    if (!parent || !slug) return '';
    return `${parent === '/' ? '' : parent}/${slug}`;
  }

  get cloneEffectiveTitle(): string {
    return this.cloneTitle.trim() || suggestProjectTitleFromUrl(this.cloneUrl);
  }

  get cloneNameError(): string | null {
    return validateProjectFolderName(this.cloneEffectiveTitle);
  }

  get cloneFolderSlug(): string {
    return sanitizeProjectFolderSlug(this.cloneEffectiveTitle);
  }

  get canSubmit(): boolean {
    if (this.submitting || projectSetupRequestStore.current?.mode !== 'setup') return false;
    if (this.activeTab === 'existing') {
      return (
        Boolean(this.existingResolvedPath) &&
        this.existingInspectStatus !== 'loading' &&
        this.existingInspectStatus !== 'error'
      );
    }
    if (this.activeTab === 'new') {
      return (
        Boolean(this.newName.trim()) &&
        !this.newNameError &&
        Boolean(this.parentResolvedPath) &&
        this.parentInspectStatus !== 'loading' &&
        this.parentInspectStatus !== 'error' &&
        !this.parentGuard.blocked
      );
    }
    return (
      Boolean(this.cloneUrl.trim()) &&
      Boolean(this.cloneFolderSlug) &&
      !this.cloneNameError &&
      Boolean(this.parentResolvedPath) &&
      this.parentInspectStatus !== 'loading' &&
      this.parentInspectStatus !== 'error' &&
      !this.parentGuard.blocked
    );
  }

  get pickerInitialPath(): string {
    const req = projectSetupRequestStore.current;
    if (req?.mode === 'pickFolder') return req.initialPath || '~';
    if (this.pickerTarget === 'existing') {
      return this.existingResolvedPath || this.parentResolvedPath || '~';
    }
    return this.parentResolvedPath || '~';
  }

  cancelPending(): void {
    this.#activeOperation?.cancel();
    this.#activeOperation = null;
    this.#recentScope.next();
    this.#existingInspectScope.next();
    this.#parentInspectScope.next();
    this.#submitScope.next();
  }

  dispose(): void {
    this.#activeOperation?.cancel();
    this.#activeOperation = null;
    this.#recentScope.dispose();
    this.#existingInspectScope.dispose();
    this.#parentInspectScope.dispose();
    this.#submitScope.dispose();
  }

  recordHome(machineId: string, homePath: string): void {
    if (!homePath) return;
    this.homeByMachine = { ...this.homeByMachine, [machineId]: homePath };
  }

  resetForRequest(req: ProjectSetupRequest): void {
    this.cancelPending();
    this.submitting = false;
    this.submitError = '';
    this.operationStatus = '';
    this.pickerError = '';
    this.#clearExistingInspection();
    this.#clearParentInspection();
    this.newName = '';
    this.initGit = true;
    this.cloneUrl = '';
    this.cloneTitle = '';
    this.cloneTitleEdited = false;

    if (req.mode === 'pickFolder') {
      this.machine = req.machine || 'local';
      this.view = 'picker';
      this.pickerTarget = 'standalone';
      this.existingPath = '';
      this.existingTitle = '';
      this.existingTitleEdited = false;
      this.parentPath = '';
      return;
    }

    this.machine = req.machine?.trim() || 'local';
    this.activeTab = req.initialTab ?? 'existing';
    this.view = 'form';
    this.pickerTarget = 'existing';

    const initialPath = req.initialPath?.trim() ?? '';
    if (this.activeTab === 'existing') {
      this.existingPath = initialPath;
      this.existingTitle = initialPath ? suggestProjectTitleFromPath(initialPath) : '';
      this.existingTitleEdited = false;
      this.parentPath = this.#recentParentFromStore(this.machine);
    } else {
      this.existingPath = '';
      this.existingTitle = '';
      this.existingTitleEdited = false;
      this.parentPath = initialPath || this.#recentParentFromStore(this.machine);
    }
    void this.#hydrateRecentParent(this.machine);
  }

  setMachine(nextMachine: string): void {
    if (nextMachine === this.machine) return;
    this.machine = nextMachine;
    this.submitError = '';
    this.existingPath = '';
    this.existingTitle = '';
    this.existingTitleEdited = false;
    this.#clearExistingInspection();
    this.#clearParentInspection();
    this.parentPath = this.#recentParentFromStore(nextMachine);
    void this.#hydrateRecentParent(nextMachine);
  }

  setExistingPath(nextPath: string): void {
    this.existingPath = nextPath;
    this.submitError = '';
    if (!this.existingTitleEdited) {
      this.existingTitle = suggestProjectTitleFromPath(nextPath);
    }
  }

  setExistingTitle(nextTitle: string): void {
    this.existingTitle = nextTitle;
    this.existingTitleEdited = nextTitle.trim().length > 0;
  }

  setNewName(nextName: string): void {
    this.newName = nextName;
    this.submitError = '';
  }

  setParentPath(nextPath: string): void {
    this.parentPath = nextPath;
    this.submitError = '';
  }

  setInitGit(enabled: boolean): void {
    this.initGit = enabled;
  }

  setCloneUrl(nextUrl: string): void {
    this.cloneUrl = nextUrl;
    this.submitError = '';
    if (!this.cloneTitleEdited) {
      this.cloneTitle = suggestProjectTitleFromUrl(nextUrl);
    }
  }

  setCloneTitle(nextTitle: string): void {
    this.cloneTitle = nextTitle;
    this.cloneTitleEdited = nextTitle.trim().length > 0;
  }

  openInlinePicker(target: 'existing' | 'parent'): void {
    this.pickerTarget = target;
    this.pickerError = '';
    this.view = 'picker';
  }

  switchGuardToExisting(repoRoot: string, repoName: string): void {
    this.activeTab = 'existing';
    this.existingPath = repoRoot;
    this.existingTitle = repoName;
    this.existingTitleEdited = false;
    this.submitError = '';
  }

  useGuardParent(suggestedParent: string): void {
    this.parentPath = suggestedParent;
    this.submitError = '';
  }

  async inspectExisting(targetMachine: string, targetPath: string): Promise<void> {
    if (!targetPath) {
      this.#clearExistingInspection();
      return;
    }
    const signal = this.#existingInspectScope.next();
    this.existingInspectStatus = 'loading';
    this.existingInspectError = '';
    try {
      const res = await inspectProjectPath(
        { machine: targetMachine, path: targetPath },
        signal,
        'project-setup:inspectExisting'
      );
      if (signal.aborted) return;
      this.existingInspection = res;
      this.existingInspectStatus = 'ready';
      if (!this.existingTitleEdited) {
        this.existingTitle = res.inspection.title || suggestProjectTitleFromPath(targetPath);
      }
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      this.existingInspection = null;
      this.existingInspectStatus = 'error';
      this.existingInspectError = presentError(error).summary;
    }
  }

  async inspectParent(targetMachine: string, targetPath: string): Promise<void> {
    if (!targetPath) {
      this.#clearParentInspection();
      return;
    }
    const signal = this.#parentInspectScope.next();
    this.parentInspectStatus = 'loading';
    this.parentInspectError = '';
    try {
      const res = await inspectProjectPath(
        { machine: targetMachine, path: targetPath },
        signal,
        'project-setup:inspectParent'
      );
      if (signal.aborted) return;
      this.parentInspection = res;
      this.parentInspectStatus = 'ready';
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      this.parentInspection = null;
      this.parentInspectStatus = 'error';
      this.parentInspectError = presentError(error).summary;
    }
  }

  async pickNativeExisting(): Promise<void> {
    const signal = this.#submitScope.next();
    this.submitError = '';
    try {
      const picked = await pickNativeOsFolder(
        this.existingResolvedPath || this.parentResolvedPath || null,
        signal
      );
      if (signal.aborted) return;
      if (picked.path) this.setExistingPath(picked.path);
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
      this.submitError = presentError(error).summary;
    }
  }

  async confirmPicker(pickedPath: string, onDoneStandalone: () => void): Promise<boolean> {
    const currentReq = projectSetupRequestStore.current;
    if (!currentReq) return false;
    if (currentReq.mode === 'pickFolder') {
      this.submitting = true;
      this.pickerError = '';
      try {
        await currentReq.onPicked(pickedPath);
        onDoneStandalone();
        return true;
      } catch (error) {
        if (!isSocketAbort(error)) {
          this.pickerError = presentError(error).summary;
        }
        return false;
      } finally {
        this.submitting = false;
      }
    }

    if (this.pickerTarget === 'existing') {
      this.setExistingPath(pickedPath);
    } else {
      this.parentPath = pickedPath;
      this.submitError = '';
    }
    this.view = 'form';
    return true;
  }

  async submit(
    onProjectCreated: (
      project: ProjectSetupCreated,
      request: Extract<ProjectSetupRequest, { mode: 'setup' }>
    ) => void
  ): Promise<void> {
    const currentReq = projectSetupRequestStore.current;
    if (!this.canSubmit || !currentReq || currentReq.mode !== 'setup') return;

    this.submitting = true;
    this.submitError = '';
    this.operationStatus = '';

    if (this.activeTab === 'existing') {
      const signal = this.#submitScope.next();
      try {
        const res = await addExistingProject(
          {
            machine: this.machine,
            path: this.existingSubmitPath,
            title: this.existingTitle.trim() || null
          },
          signal
        );
        if (signal.aborted) return;
        const created: ProjectSetupCreated = {
          id: res.project.id,
          machine: res.project.machine,
          title: res.project.title,
          rootPath: res.project.rootPath
        };
        this.submitting = false;
        projectSetupRequestStore.close();
        onProjectCreated(created, currentReq);
      } catch (error) {
        if (signal.aborted || isSocketAbort(error)) return;
        this.submitError = presentError(error).summary;
        this.submitting = false;
      }
      return;
    }

    const kind = this.activeTab === 'clone' ? 'clone' : this.initGit ? 'git' : 'empty';
    const name = this.activeTab === 'clone' ? this.cloneFolderSlug : this.newFolderSlug;
    const title = this.activeTab === 'clone' ? this.cloneEffectiveTitle : this.newName.trim();
    const source = this.activeTab === 'clone' ? this.cloneUrl.trim() : null;
    this.operationStatus =
      this.activeTab === 'clone' ? `Cloning into ${title || name}…` : 'Creating project…';

    this.#activeOperation?.cancel();
    this.#activeOperation = startCreateProject(
      {
        machine: this.machine,
        parentPath: this.parentResolvedPath || '/',
        name,
        title,
        kind,
        source
      },
      {
        onUpdate: (status: GitOperationStatusDto) => {
          if (this.activeTab !== 'clone') return;
          if (status.state === 'queued') {
            this.operationStatus = 'Preparing repository clone…';
          } else if (status.state === 'running') {
            this.operationStatus = `Cloning into ${title || name}…`;
          }
        },
        onSucceeded: (project) => {
          this.#activeOperation = null;
          this.submitting = false;
          this.operationStatus = '';
          const created: ProjectSetupCreated = {
            id: project.id,
            machine: project.machine,
            title: project.title,
            rootPath: project.rootPath
          };
          projectSetupRequestStore.close();
          onProjectCreated(created, currentReq);
        },
        onFailed: (errMessage) => {
          this.#activeOperation = null;
          this.submitting = false;
          this.operationStatus = '';
          this.submitError = errMessage;
        }
      }
    );
  }

  #clearExistingInspection(): void {
    this.#existingInspectScope.next();
    this.existingInspection = null;
    this.existingInspectStatus = 'idle';
    this.existingInspectError = '';
  }

  #clearParentInspection(): void {
    this.#parentInspectScope.next();
    this.parentInspection = null;
    this.parentInspectStatus = 'idle';
    this.parentInspectError = '';
  }

  #recentParentFromStore(machineId: string): string {
    const recent = projectDirectoryStore.list
      .filter((project) => project.machine === machineId && project.lastUsedAt != null)
      .sort((a, b) => (b.lastUsedAt ?? 0) - (a.lastUsedAt ?? 0))[0];
    if (!recent) return '';
    return recent.rootPath.slice(0, recent.rootPath.lastIndexOf('/')) || '/';
  }

  async #hydrateRecentParent(machineId: string): Promise<void> {
    const signal = this.#recentScope.next();
    try {
      const recent = await readRecentParent(machineId, signal);
      if (signal.aborted || this.machine !== machineId) return;
      if (recent && !this.parentPath.trim()) {
        this.parentPath = normalizeFolderPath(recent);
      }
    } catch (error) {
      if (signal.aborted || isSocketAbort(error)) return;
    }
  }
}
