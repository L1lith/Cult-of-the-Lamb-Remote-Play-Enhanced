/**
 * Starts the Astro dev server on the project's dev port.
 *
 * The port is passed on the command line (`astro dev --port ...`): a
 * `vite.server.port` alone leaves Astro free to fall back to its default 4321.
 *
 * The host is pinned to 127.0.0.1 for the same reason: "localhost" can resolve
 * to ::1 first on Windows, so the server would try to bind a different address
 * than the one that had just been cleared. One address family, one answer.
 *
 * The port is cleared first, and once more with a retry, because a crashed run
 * or a slow-teardown process can still hold it for a moment.
 */
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

import { DEV_PORT } from './dev-port.mjs';
import { freePort } from './free-port.mjs';

const appRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const HOST = '127.0.0.1';

function start() {
  const args = [
    'astro',
    'dev',
    '--port',
    String(DEV_PORT),
    '--host',
    HOST,
  ];

  return spawn('npx', args, {
    cwd: appRoot,
    stdio: ['inherit', 'pipe', 'inherit'],
    shell: process.platform === 'win32',
    env: process.env,
  });
}

const freed = await freePort(DEV_PORT);
if (!freed) process.exit(1);

let child = start();
let retried = false;

// Astro is the one that reports the failure, so watch its output rather than
// assuming the port stayed free while npx and Astro booted.
child.stdout.on('data', (chunk) => {
  const text = chunk.toString();
  process.stdout.write(text);

  if (retried) return;
  if (!/already in use|EADDRINUSE/i.test(text)) return;

  retried = true;
  console.log(`dev port ${DEV_PORT} was taken again during startup; clearing it once more`);

  child.removeAllListeners('exit');
  child.kill();

  void freePort(DEV_PORT).then((ok) => {
    if (!ok) process.exit(1);

    child = start();
    wireExit(child);
  });
});

child.on('exit', (code, signal) => {
  if (signal) process.kill(process.pid, signal);
  process.exit(code ?? 0);
});

function wireExit(process1) {
  process1.on('exit', (code, signal) => {
    if (signal) process.kill(process.pid, signal);
    process.exit(code ?? 0);
  });
}

for (const forwarded of ['SIGINT', 'SIGTERM']) {
  process.on(forwarded, () => child.kill(forwarded));
}
