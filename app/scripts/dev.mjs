/**
 * Starts the Astro dev server on the project's dev port.
 *
 * The port is passed on the command line (`astro dev --port ...`) rather than
 * only through config: Astro's own default is 4321, and a `vite.server.port`
 * alone does not always win, which is how "port 4321 is already in use" could
 * still appear after the port had been moved.
 *
 * The port is cleared first so a crashed run does not block the next one.
 */
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

import { DEV_PORT } from './dev-port.mjs';
import { freePort } from './free-port.mjs';

const appRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

const freed = await freePort(DEV_PORT);
if (!freed) process.exit(1);

const args = ['astro', 'dev', '--port', String(DEV_PORT), '--host', 'localhost'];

const child = spawn('npx', args, {
  cwd: appRoot,
  stdio: 'inherit',
  shell: process.platform === 'win32',
  env: process.env,
});

child.on('exit', (code, signal) => {
  if (signal) process.kill(process.pid, signal);
  process.exit(code ?? 0);
});

for (const forwarded of ['SIGINT', 'SIGTERM']) {
  process.on(forwarded, () => child.kill(forwarded));
}
