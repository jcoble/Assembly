import adapter from '@sveltejs/adapter-static';
import { vitePreprocess } from '@sveltejs/vite-plugin-svelte';
import type { Config } from '@sveltejs/kit';

const config: Config = {
  preprocess: vitePreprocess(),
  kit: {
    adapter: adapter({
      pages: 'build',
      assets: 'build',
      fallback: 'index.html'
    }),
    alias: {
      '@/app': 'src/app/index.ts',
      '@/app/*': 'src/app/*',
      '@/pages': 'src/pages',
      '@/features': 'src/features',
      '@/entities': 'src/entities',
      '@/shared': 'src/shared'
    }
  }
};

export default config;
