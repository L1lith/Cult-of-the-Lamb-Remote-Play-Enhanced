import { defineConfig } from 'astro/config';
import solid from '@astrojs/solid-js';

export default defineConfig({
  integrations: [solid()],
  output: 'static',
  outDir: './dist',
  vite: {
    clearScreen: false,
    server: {
      port: 4321,
      strictPort: true,
      watch: {
        // Tauri's Rust target directory and the Astro output are not
        // frontend sources. Watching them can exhaust file handles or
        // surface transient ENOENT/EPERM errors from the Rust build.
        ignored: [
          '**/src-tauri/**',
          '**/dist/**',
          '**/.astro/**',
          '**/node_modules/**',
        ],
      },
    },
  },
});
