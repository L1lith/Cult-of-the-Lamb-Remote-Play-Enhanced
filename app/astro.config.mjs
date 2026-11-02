import { defineConfig } from 'astro/config';
import solid from '@astrojs/solid-js';

import { DEV_PORT } from './scripts/dev-port.mjs';

export default defineConfig({
  integrations: [solid()],
  output: 'static',
  outDir: './dist',
  vite: {
    clearScreen: false,
    server: {
      // Kept in sync with src-tauri/tauri.conf.json (devUrl) and
      // scripts/dev-port.mjs, which frees the port before the dev server starts.
      port: DEV_PORT,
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
