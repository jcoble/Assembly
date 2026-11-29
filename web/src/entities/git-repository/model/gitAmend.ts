import type { GitPanelState } from './gitPanelStore.svelte';

export function createGitAmend(state: GitPanelState) {
  let prefill = '';
  let prefillKey: string | null = null;
  const putByAmend = () => (state.targetKey === prefillKey ? prefill : '');

  return {
    set(on: boolean): void {
      const put = putByAmend();
      prefill = '';
      state.amend = on;
      if (!on) {
        if (put !== '' && state.commitMessage === put) state.commitMessage = '';
        return;
      }
      const subject = state.historyPath === '' ? (state.history[0]?.subject ?? '') : '';
      if (state.commitMessage.trim() !== '' || subject === '') return;
      state.commitMessage = prefill = subject;
      prefillKey = state.targetKey;
    },
    messageFor(text: string): string {
      return text === putByAmend() ? '' : text;
    },
    finish(): void {
      prefill = '';
      state.commitMessage = '';
      state.amend = false;
    }
  };
}
