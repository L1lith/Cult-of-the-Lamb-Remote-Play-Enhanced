import { createMemo, createSignal, For, onMount, Show } from 'solid-js';

import {
  capabilityCounts,
  featureLabel,
  parseCapabilities,
} from './../lib/config.js';
import {
  checkForUpdates,
  deployMod,
  getAppState,
  launchGame,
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

export default function App() {
  const [appState, setAppState] = createSignal(null);
  const [capabilities, setCapabilities] = createSignal(null);
  const [status, setStatus] = createSignal({ kind: 'idle', message: '' });
  const [busy, setBusy] = createSignal(false);
  const [overrideDir, setOverrideDir] = createSignal('');
  const [updateInfo, setUpdateInfo] = createSignal(null);
  const [loaderConflict, setLoaderConflict] = createSignal(false);
  const [uninstallConfirm, setUninstallConfirm] = createSignal(false);

  const counts = createMemo(() => capabilityCounts(capabilities()));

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
    setBusy(true);
    try {
      const update = await checkForUpdates();
      setUpdateInfo(update);
      setStatus({
        kind: update.available ? 'ok' : 'idle',
        message: update.available
          ? `Version ${update.version} is available.`
          : (update.reason ?? 'You are up to date.'),
      });
    } catch (error) {
      setStatus({ kind: 'error', message: String(error) });
    } finally {
      setBusy(false);
    }
  };

  const installUpdate = async () => {
    const update = updateInfo();
    if (!update?.install) return;

    setBusy(true);
    setStatus({ kind: 'ok', message: 'Downloading update…' });
    try {
      await update.install();
    } catch (error) {
      setStatus({ kind: 'error', message: String(error) });
    } finally {
      setBusy(false);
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
              <button class="button ghost" onClick={updates} disabled={busy()}>
                Check for app updates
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

          <Show when={updateInfo()?.available}>
            <div class="update-box">
              <strong>App update {updateInfo().version}</strong>
              <p>{updateInfo().body || 'A new version is available.'}</p>
              <button class="button primary" onClick={installUpdate} disabled={busy()}>
                Install and restart
              </button>
            </div>
          </Show>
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
