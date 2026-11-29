class WorkbenchLayoutStore {
  railOpen = $state<boolean>(true);
  railWidth = $state<number>(268);
  rightPanelWidth = $state<number>(318);
  chatSplitRatio = $state<number>(0.46);

  setRailWidth(width: number): void {
    this.railWidth = Math.round(Math.min(540, Math.max(210, width)));
  }

  setRightPanelWidth(width: number): void {
    this.rightPanelWidth = Math.round(Math.min(720, Math.max(240, width)));
  }

  setChatSplitRatio(ratio: number): void {
    this.chatSplitRatio = Math.min(0.75, Math.max(0.25, ratio));
  }
}

export const workbenchLayoutStore = new WorkbenchLayoutStore();
