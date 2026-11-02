/**
 * Free a TCP port before a dev server binds it.
 *
 * Import it (`freePort(port)`) or run it (`node scripts/free-port.mjs [port]`).
 *
 * Cross-platform on purpose: `lsof`/`fuser` on Linux and macOS, `netstat` +
 * `taskkill` on Windows. Uses only Node built-ins so it needs no install.
 */
import { execFileSync } from 'node:child_process';
import { createServer } from 'node:net';
import { setTimeout as sleep } from 'node:timers/promises';
import { pathToFileURL } from 'node:url';

import { DEV_PORT } from './dev-port.mjs';

export const sleepMs = sleep;

function run(command, args) {
  try {
    return execFileSync(command, args, {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore'],
    });
  } catch (error) {
    // A non-zero exit just means "nothing found"; the message is only noise.
    return error.stdout?.toString() ?? '';
  }
}

function pidsOnPosix(targetPort) {
  const byLsof = run('lsof', ['-ti', `tcp:${targetPort}`])
    .split('\n')
    .map((line) => line.trim())
    .filter(Boolean);

  if (byLsof.length > 0) return byLsof;

  return run('fuser', [`${targetPort}/tcp`])
    .split(/\s+/)
    .map((line) => line.trim())
    .filter((value) => /^\d+$/.test(value));
}

function pidsOnWindows(targetPort) {
  const output = run('netstat', ['-ano', '-p', 'tcp']);
  const pids = new Set();

  for (const line of output.split('\n')) {
    const columns = line.trim().split(/\s+/);
    if (columns.length < 5) continue;

    const [, local, , state, pid] = columns;
    if (!local.endsWith(`:${targetPort}`)) continue;
    if (state !== 'LISTENING') continue;
    if (!/^\d+$/.test(pid)) continue;

    pids.add(pid);
  }

  return [...pids];
}

function kill(pid) {
  if (process.platform === 'win32') {
    run('taskkill', ['/PID', pid, '/F', '/T']);
    return;
  }

  try {
    process.kill(Number(pid), 'SIGKILL');
  } catch {
    // Already gone, which is the outcome we wanted.
  }
}

export function canBind(targetPort) {
  return new Promise((resolve) => {
    const server = createServer();

    server.once('error', () => resolve(false));
    server.once('listening', () => {
      server.close(() => resolve(true));
    });

    // Mirror Astro: bind the loopback address it serves on.
    server.listen(targetPort, '127.0.0.1');
  });
}

/**
 * Stops whatever listens on the port and resolves once it can be bound again.
 * Returns true when the port is usable.
 */
export async function freePort(port) {
  const pids = process.platform === 'win32' ? pidsOnWindows(port) : pidsOnPosix(port);

  if (pids.length === 0) {
    console.log(`dev port ${port} is free`);
    return true;
  }

  for (const pid of pids) {
    console.log(`dev port ${port} held by pid ${pid}, stopping it`);
    kill(pid);
  }

  for (let attempt = 0; attempt < 20; attempt += 1) {
    if (await canBind(port)) {
      console.log(`dev port ${port} is free`);
      return true;
    }

    await sleep(150);
  }

  console.error(
    `dev port ${port} is still busy after killing ${pids.join(', ')}; ` +
      'close the process holding it and try again.',
  );

  return false;
}

const invokedDirectly =
  process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href;

if (invokedDirectly) {
  const port = Number(process.argv[2] ?? DEV_PORT);
  const freed = await freePort(port);
  process.exit(freed ? 0 : 1);
}
