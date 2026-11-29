import type { BackendBootstrap } from '@/shared/api';

declare global {
  interface Window {
    __BACKEND__?: BackendBootstrap;
    __assemblyHybridSync?: (event: unknown) => void;
    ipc?: {
      postMessage: (message: string) => void;
    };
  }
}

export {};
