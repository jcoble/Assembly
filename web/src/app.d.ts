import type { BackendBootstrap } from '@/shared/api';

declare global {
  interface Window {
    __BACKEND__?: BackendBootstrap;
    ipc?: {
      postMessage: (message: string) => void;
    };
  }
}

export {};
