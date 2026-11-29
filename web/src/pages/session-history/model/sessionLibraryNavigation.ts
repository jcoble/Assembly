/**
 * Small bridge for activating the Session History view without widening the shell frame contract.
 */
type OpenHandler = () => void;

let openHandler: OpenHandler | null = null;

export function registerSessionLibraryOpenHandler(handler: OpenHandler): () => void {
  openHandler = handler;
  return () => {
    if (openHandler === handler) openHandler = null;
  };
}

export function openSessionLibrary(): void {
  openHandler?.();
}
