import { sveltekit } from '@sveltejs/kit/vite';
import tailwindcss from '@tailwindcss/vite';
import { defineConfig } from 'vite';

export default defineConfig({
  plugins: [tailwindcss(), sveltekit()],
  server: {
    host: '127.0.0.1',
    port: 5180,
    strictPort: true,
    watch: {
      ignored: ['**/.assembly-profile/**', '**/.assembly-profile-fresh/**']
    }
  },
  preview: {
    host: '127.0.0.1',
    port: 5180,
    strictPort: true
  }
});
