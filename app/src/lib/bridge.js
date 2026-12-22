/**
 * Thin bridge to the Tauri shell. In a plain browser (`npm run dev`) the app
 * still runs in demo mode so the UI can be developed and tested without Rust.
 */

const DEMO_CONFIG_KEY = 'rpe.demo.config';

export function isTauri() {
  return typeof window !== 'undefined' && '__TAURI_INTERNALS__' in window;
}

async function invoke(command, args = {}) {
  const api = await import('@tauri-apps/api/core');
  return api.invoke(command, args);
}

export async function getAppState() {
  if (!isTauri()) {
    return {
      demo: true,
      gameDir: null,
      exePath: null,
      loaderInstalled: false,
      modInstalled: false,
      modVersion: null,
      appVersion: '0.1.0',
      configText: localStorage.getItem(DEMO_CONFIG_KEY) ?? '',
      capabilitiesText: null,
      configPath: null,
      modDir: null,
    };
  }

  return invoke('get_app_state');
}

export async function saveConfig(configText, gameDir = null) {
  if (!isTauri()) {
    localStorage.setItem(DEMO_CONFIG_KEY, configText);
    return { path: 'browser localStorage (demo mode)' };
  }

  return invoke('save_config', { configText, gameDir });
}

export async function deployMod(gameDir, replaceLoader = false) {
  if (!isTauri()) {
    throw new Error('Deploying the mod requires the desktop app.');
  }
  return invoke('deploy_mod', { gameDir, replaceLoader });
}

export async function uninstallMod(gameDir) {
  if (!isTauri()) {
    throw new Error('Uninstalling the mod requires the desktop app.');
  }
  return invoke('uninstall_mod', { gameDir });
}

export async function launchGame() {
  if (!isTauri()) {
    throw new Error('Launching the game requires the desktop app.');
  }
  return invoke('launch_game');
}

export async function openPath(path) {
  if (!isTauri() || !path) return;
  return invoke('open_path', { path });
}

/**
 * Ask the Rust shell whether a newer signed build exists.
 *
 * Returns `{ currentVersion, update, error }`: `update: null, error: null`
 * means up to date, while a non-null `error` means the check could not be
 * completed.
 */
export async function checkForUpdates() {
  if (!isTauri()) {
    return {
      currentVersion: '0.1.0',
      update: null,
      error: 'Updates require the desktop app.',
    };
  }

  return invoke('check_for_updates');
}

/** Download and install the update found by `checkForUpdates`, then restart. */
export async function installUpdate() {
  if (!isTauri()) {
    throw new Error('Installing an update requires the desktop app.');
  }
  return invoke('install_update');
}

/** Subscribe to download/install progress from the Rust updater. */
export async function onUpdateProgress(handler) {
  if (!isTauri()) return () => {};
  const { listen } = await import('@tauri-apps/api/event');
  return listen('update://progress', (event) => handler(event.payload));
}
