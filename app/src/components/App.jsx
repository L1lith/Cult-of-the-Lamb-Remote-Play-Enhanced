import { createMemo, createSignal, For, onCleanup, onMount, Show } from 'solid-js';

import {
  capabilityCounts,
  featureLabel,
  parseCapabilities,
} from './../lib/config.js';
import {
  checkForUpdates,
  deployMod,
  getAppState,
  installUpdate,
  launchGame,
  onUpdateProgress,
  openPath,
  uninstallMod,
} from './../lib/bridge.js';

const STATE_LABELS = {
  active: 'Active',
  degraded: 'Degraded',
  unavailable: 'Unavailable',
};

const OVERRIDE_KEY = 'rpe.gameDirOverride';

function StatusBadge(props) {
  return <span class={`badge ${props.state}`}>{STATE_LABELS[props.state] ?? props.state}</span>;
}

function formatBytes(bytes) {
  if (!bytes) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB'];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${value >= 10 || unit === 0 ? Math.round(value) : value.toFixed(1)} ${units[unit]}`;
}

export default function App() {
  const [appState, setAppState] = createSignal(null);
  const [capabilities, setCapabilities] = createSignal(null);
  const [status, setStatus] = createSignal({ kind: 'idle', message: '' });
  const [busy, setBusy] = createSignal(false);
  const [overrideDir, setOverrideDir] = createSignal('');
  const [updateCheck, setUpdateCheck] = createSignal(null);
  const [updateBusy, setUpdateBusy] = createSignal(false);
  const [installing, setInstalling] = createSignal(false);
  const [updateProgress, setUpdateProgress] = createSignal(null);
  const [updateNoticeDismissed, setUpdateNoticeDismissed] = createSignal(false);
  const [installError, setInstallError] = createSignal('');
  const [loaderConflict, setLoaderConflict] = createSignal(false);
  const [uninstallConfirm, setUninstallConfirm] = createSignal(false);

  const counts = createMemo(() => capabilityCounts(capabilities()));
  const availableUpdate = createMemo(() => updateCheck()?.update ?? null);
  const updateProgressText = createMemo(() => {
    const progress = updateProgress();
    if (!progress) return '';
    if (progress.phase === 'installing') return 'Installing update…';
    if (progress.phase === 'downloading') {
      return progress.total
        ? `Downloading ${formatBytes(progress.downloaded)} of ${formatBytes(progress.total)}…`
        : `Downloading ${formatBytes(progress.downloaded)}…`;
    }
    return '';
  });

  const applyState = (state) => {
    setAppState(state);
    setCapabilities(parseCapabilities(state.capabilitiesText));
    if (state.notice) setStatus({ kind: 'error', message: state.notice });
  };

  const refresh = async (preserveConfig = false) => {
    setLoaderConflict(false);
    setBusy(true);
    try {
      const state = await getAppState(overrideDir() || undefined);
      if (preserveConfig) {
        setAppState(state);
        setCapabilities(parseCapabilities(state.capabilitiesText));
      } else {
        applyState(state);
      }
    } catch (error) {
      setStatus({ kind: 'error', message: String(error) });
    } finally {
      setBusy(false);
    }
  };

  onMount(() => {
    const storedOverride = localStorage.getItem(OVERRIDE_KEY);
    if (storedOverride) setOverrideDir(storedOverride);
    refresh();

    let disposed = false;
    let unlisten = null;
    onUpdateProgress((payload) => setUpdateProgress(payload))
      .then((off) => {
        if (disposed) off();
        else unlisten = off;
      })
      .catch(() => undefined);

    // One quiet check after launch. Only a positive answer opens the update
    // notice; network errors stay in the App updates card.
    const timer = window.setTimeout(() => {
      void checkForUpdates()
        .then((result) => {
          if (!disposed) setUpdateCheck(result);
        })
        .catch((error) => {
          if (!disposed) {
            setUpdateCheck({
              currentVersion: appState()?.appVersion ?? '',
              update: null,
              error: String(error),
            });
          }
        });
    }, 4000);

    onCleanup(() => {
      disposed = true;
      window.clearTimeout(timer);
      try {
        unlisten?.();
      } catch {
        /* the window may already be gone */
      }
    });
  });

  const useOverride = () => {
    const value = overrideDir().trim();
    if (value) localStorage.setItem(OVERRIDE_KEY, value);
    else localStorage.removeItem(OVERRIDE_KEY);
    refresh();
  };

  const deploy = async (replaceLoader = false) => {
    const state = appState();
    if (!state?.gameDir) {
      setStatus({ kind: 'error', message: 'Set the game folder first.' });
      return;
    }

    setBusy(true);
    setLoaderConflict(false);
    try {
      const result = await deployMod(state.gameDir, replaceLoader);
      setStatus({ kind: 'ok', message: result.message ?? 'Mod deployed.' });
      await refresh(true);
    } catch (error) {
      const message = String(error);
      if (!replaceLoader && message.includes('different winhttp.dll')) {
        setLoaderConflict(true);
        setStatus({
          kind: 'error',
          message: 'Another loader is using winhttp.dll. Back it up and replace it to continue.',
        });
      } else {
        setStatus({ kind: 'error', message });
      }
    } finally {
      setBusy(false);
    }
  };

  const uninstall = async () => {
    const state = appState();
    if (!state?.gameDir) {
      setStatus({ kind: 'error', message: 'Set the game folder first.' });
      return;
    }

    setBusy(true);
    try {
      const result = await uninstallMod(state.gameDir);
      setUninstallConfirm(false);
      setStatus({ kind: 'ok', message: result.message ?? 'Mod uninstalled.' });
      await refresh(false);
    } catch (error) {
      setStatus({ kind: 'error', message: String(error) });
    } finally {
      setBusy(false);
    }
  };

  const reveal = async (path) => {
    try {
      await openPath(path);
    } catch (error) {
      setStatus({ kind: 'error', message: String(error) });
    }
  };

  const launch = async () => {
    setBusy(true);
    try {
      await launchGame();
      setStatus({ kind: 'ok', message: 'Asked Steam to launch Cult of the Lamb.' });
    } catch (error) {
      setStatus({ kind: 'error', message: String(error) });
    } finally {
      setBusy(false);
    }
  };

  const updates = async () => {
    setUpdateBusy(true);
    setInstallError('');
    try {
      const result = await checkForUpdates();
      setUpdateCheck(result);
      if (result.update) setUpdateNoticeDismissed(false);
    } catch (error) {
      setUpdateCheck({
        currentVersion: appState()?.appVersion ?? '',
        update: null,
        error: String(error),
      });
    } finally {
      setUpdateBusy(false);
    }
  };

  const installNow = async () => {
    if (installing()) return;
    setInstalling(true);
    setInstallError('');
    setUpdateProgress(null);
    try {
      // Success restarts the app and never resolves.
      await installUpdate();
    } catch (error) {
      setInstalling(false);
      setUpdateProgress(null);
      setInstallError(String(error));
    }
  };

  return (
    <div class="app-shell">
      <header class="app-header">
        <div>
          <p class="eyebrow">Cult of the Lamb · Local co-op up to 4</p>
          <h1>Remote Play Enhanced</h1>
          <p class="subtitle">
            Four-player co-op, dynamic split screen, free-moving dialogue and bulk tithes.
          </p>
        </div>
        <div class="header-side">
          <Show when={appState()?.appVersion}>
            <span class="version-pill">app {appState().appVersion}</span>
          </Show>
          <Show when={appState()?.modVersion}>
            <span class="version-pill">mod {appState().modVersion}</span>
          </Show>
          <Show when={appState()?.demo}>
            <span class="version-pill demo">browser demo</span>
          </Show>
        </div>
      </header>

      <Show when={status().message}>
        <div class={`status-line ${status().kind}`}>{status().message}</div>
      </Show>

      <Show when={availableUpdate() && !updateNoticeDismissed()}>
        <div class="update-toast" role="status" aria-live="polite">
          <div class="update-toast-body">
            <strong>Version {availableUpdate().version} is available</strong>
            <p>{availableUpdate().notes || 'A new version of Remote Play Enhanced is ready to install.'}</p>
            <Show when={updateProgressText()}>
              <span class="update-progress">{updateProgressText()}</span>
            </Show>
            <Show when={installError()}>
              <span class="update-error">{installError()}</span>
            </Show>
          </div>
          <div class="update-toast-actions">
            <button
              class="button ghost"
              onClick={() => setUpdateNoticeDismissed(true)}
              disabled={installing()}
            >
              Later
            </button>
            <button class="button primary" onClick={installNow} disabled={installing()}>
              {installing() ? 'Installing…' : 'Install update'}
            </button>
          </div>
        </div>
      </Show>

      <main class="grid">
        <section class="card span-2">
          <div class="card-head">
            <h2>Game install</h2>
            <button class="button ghost" onClick={() => refresh()} disabled={busy()}>Rescan</button>
          </div>

          <Show
            when={appState()?.gameDir}
            fallback={
              <div class="empty-state">
                <p>No Cult of the Lamb install detected in the Steam library folders.</p>
                <div class="inline-row">
                  <input
                    type="text"
                    placeholder="D:\\SteamLibrary\\steamapps\\common\\Cult of the Lamb"
                    value={overrideDir()}
                    onInput={(event) => setOverrideDir(event.currentTarget.value)}
                  />
                  <button class="button" onClick={useOverride} disabled={busy()}>Use folder</button>
                </div>
              </div>
            }
          >
            <div class="facts">
              <div class="fact">
                <span class="fact-label">Folder</span>
                <code>{appState().gameDir}</code>
                <button class="link" onClick={() => reveal(appState().gameDir)}>open</button>
              </div>
              <div class="fact">
                <span class="fact-label">Loader</span>
                <StatusBadge state={appState().loaderInstalled ? 'active' : 'unavailable'} />
              </div>
              <div class="fact">
                <span class="fact-label">Mod</span>
                <StatusBadge state={appState().modInstalled ? 'active' : 'unavailable'} />
                <code>{appState().modVersion ?? (appState().modInstalled ? 'not run yet' : 'not installed')}</code>
              </div>
            </div>

            <div class="actions">
              <button
                class="button primary"
                onClick={() => deploy()}
                disabled={busy()}
              >
                Install / repair standalone mod
              </button>
              <button class="button" onClick={launch} disabled={busy()}>
                Launch through Steam
              </button>
              <Show when={appState()?.loaderInstalled || appState()?.modInstalled}>
                <button
                  class="button danger"
                  onClick={() => setUninstallConfirm(true)}
                  disabled={busy()}
                >
                  Uninstall mod
                </button>
              </Show>
            </div>

            <Show when={uninstallConfirm()}>
              <div class="warning">
                <p>
                  This removes RemotePlayEnhanced and the standalone Doorstop
                  loader it installed. A different <code>winhttp.dll</code> loader
                  is left untouched.
                </p>
                <div class="actions">
                  <button class="button danger" onClick={uninstall} disabled={busy()}>
                    Confirm uninstall
                  </button>
                  <button
                    class="button ghost"
                    onClick={() => setUninstallConfirm(false)}
                    disabled={busy()}
                  >
                    Cancel
                  </button>
                </div>
              </div>
            </Show>

            <Show when={loaderConflict()}>
              <div class="warning">
                <p>
                  Another loader, most likely BepInEx, currently owns
                  <code>winhttp.dll</code>. Replacing it disables that loader; its
                  files stay on disk as a backup.
                </p>
                <div class="actions">
                  <button
                    class="button primary"
                    onClick={() => deploy(true)}
                    disabled={busy()}
                  >
                    Back up and replace
                  </button>
                  <button
                    class="button ghost"
                    onClick={() => setLoaderConflict(false)}
                    disabled={busy()}
                  >
                    Cancel
                  </button>
                </div>
              </div>
            </Show>
          </Show>
        </section>

        <section class="card">
          <div class="card-head">
            <h2>App updates</h2>
            <button
              class="button ghost"
              onClick={updates}
              disabled={updateBusy() || installing()}
            >
              {updateBusy() ? 'Checking…' : 'Check for updates'}
            </button>
          </div>

          <div class="facts">
            <div class="fact">
              <span class="fact-label">Version</span>
              <code>{updateCheck()?.currentVersion ?? appState()?.appVersion ?? 'unknown'}</code>
            </div>
            <div class="fact">
              <span class="fact-label">Status</span>
              <Show when={updateCheck()} fallback={<span class="badge">Not checked</span>}>
                <Show
                  when={availableUpdate()}
                  fallback={
                    <Show when={updateCheck().error} fallback={<span class="badge active">Up to date</span>}>
                      <span class="badge unavailable">Check failed</span>
                    </Show>
                  }
                >
                  <span class="badge degraded">{availableUpdate().version} available</span>
                </Show>
              </Show>
            </div>
          </div>

          <Show when={updateCheck()?.error}>
            <p class="field-help update-error">{updateCheck().error}</p>
          </Show>

          <Show when={availableUpdate()}>
            <div class="update-box">
              <strong>Version {availableUpdate().version}</strong>
              <p>{availableUpdate().notes || 'A new version is available.'}</p>
              <Show when={updateProgressText()}>
                <p class="field-help">{updateProgressText()}</p>
              </Show>
              <Show when={installError()}>
                <p class="field-help update-error">{installError()}</p>
              </Show>
              <button class="button primary" onClick={installNow} disabled={installing()}>
                {installing() ? 'Installing…' : 'Install and restart'}
              </button>
            </div>
          </Show>

          <p class="field-help">
            Release builds check GitHub Releases at startup and install signed
            updates in one click. Installing restarts the app.
          </p>
        </section>

        <section class="card">
          <div class="card-head">
            <h2>Players</h2>
          </div>
          <p class="field-help">
            Up to four players, detected dynamically. Once co-op is active, extra
            controllers join automatically and disconnected guests leave. Split
            screen follows the active group, so there is no player count to choose.
          </p>
        </section>

        <section class="card">
          <div class="card-head">
            <h2>Capability report</h2>
            <Show when={capabilities()?.ok}>
              <button class="button ghost" onClick={() => refresh(true)} disabled={busy()}>Refresh</button>
            </Show>
          </div>

          <Show
            when={capabilities()?.ok}
            fallback={
              <p class="empty-state">
                {capabilities()?.error ?? 'Launch the game once with the mod installed to generate capabilities.json.'}
              </p>
            }
          >
            <div class="cap-summary">
              <span class="badge active">{counts().active} active</span>
              <span class="badge degraded">{counts().degraded} degraded</span>
              <span class="badge unavailable">{counts().unavailable} unavailable</span>
              <Show when={capabilities().unityVersion}>
                <span class="version-pill">Unity {capabilities().unityVersion}</span>
              </Show>
            </div>

            <Show when={capabilities().knownBuild === false}>
              <p class="warning">
                Unverified game build. Every target is attempted best-effort; check
                the feature rows below.
              </p>
            </Show>

            <Show when={capabilities().cotlmpPresent}>
              <p class="warning">
                COTLMP is installed. Remote Play Enhanced refuses to patch co-op while it
                is present.
              </p>
            </Show>

            <div class="cap-list">
              <For each={capabilities().features}>
                {(feature) => (
                  <div class="cap-row">
                    <div class="cap-name">
                      <strong>{featureLabel(feature.id)}</strong>
                      <StatusBadge state={feature.state} />
                    </div>
                    <p>{feature.reason || 'No reason reported.'}</p>
                  </div>
                )}
              </For>
            </div>
          </Show>
        </section>

        <section class="card">
          <div class="card-head">
            <h2>Settings</h2>
          </div>
          <p class="field-help">
            Feature toggles and every tuning value now live in the game: pause with
            Escape and choose <strong>MOD SETTINGS</strong> below Settings. Changes are
            written to <code>config.cfg</code> immediately, so the installer app no
            longer has a settings screen.
          </p>
        </section>
      </main>

    </div>
  );
}
