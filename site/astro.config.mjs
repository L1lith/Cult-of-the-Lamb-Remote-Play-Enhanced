import { defineConfig } from 'astro/config';
import solid from '@astrojs/solid-js';

const site = (process.env.SITE_URL ?? 'https://cotl-rpe.webslc.com').replace(/\/+$/, '');
const base = process.env.SITE_BASE_PATH ?? '/';
const basePath = base.endsWith('/') ? base : `${base}/`;

export default defineConfig({
  site,
  base: basePath,
  integrations: [solid()],
  output: 'static',
  outDir: './dist',
  server: {
    port: 4325,
    host: '127.0.0.1',
  },
});
