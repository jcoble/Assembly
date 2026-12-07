class WorkbenchSignalsStore {
  fileTreeRevision = $state<number>(0);
  gitWorkingCopyRevision = $state<number>(0);
  chatFocusedRevision = $state<number>(0);

  bumpFileTree(): void {
    this.fileTreeRevision += 1;
  }

  bumpGitWorkingCopy(): void {
    this.gitWorkingCopyRevision += 1;
  }

  bumpChatFocused(): void {
    this.chatFocusedRevision += 1;
  }
}

export const workbenchSignalsStore = new WorkbenchSignalsStore();
