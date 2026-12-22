import { createMemo, createSignal, For, onMount, Show } from 'solid-js';

import {
  LATEST_RELEASE_API,
  RELEASES_PAGE,
  archOf,
  assetLabel,
  assetsForPlatform,
  detectArch,
  detectPlatform,
  formatBytes,
  formatOf,
  releaseVersion,
  standaloneModAsset,
} from '../lib/releases.js';

const PLATFORMS = [
  { id: 'windows', label: 'Windows' },
  { id: 'macos', label: 'macOS' },
  { id: 'linux', label: 'Linux' },
];

const PLATFORM_LABELS = {
  windows: 'Windows',
  macos: 'macOS',
  linux: 'Linux',
};

export default function DownloadPicker() {
  const [release, setRelease] = createSignal(null);
  const [loading, setLoading] = createSignal(true);
  const [error, setError] = createSignal('');
  const [selected, setSelected] = createSignal('windows');
  const [detected, setDetected] = createSignal(null);
  const [detectedArch, setDetectedArch] = createSignal('unknown');

  const version = createMemo(() => releaseVersion(release()?.tag_name));
  const currentAssets = createMemo(() =>
    assetsForPlatform(release(), selected(), detectedArch()),
  );
  const standaloneMod = createMemo(() => standaloneModAsset(release()));

  const loadRelease = async () => {
    setLoading(true);
    setError('');
    try {
      const response = await fetch(LATEST_RELEASE_API, {
        headers: { Accept: 'application/vnd.github+json' },
      });
      if (!response.ok) {
        throw new Error(`GitHub returned ${response.status}`);
      }
      const data = await response.json();
      if (!Array.isArray(data.assets) || !data.tag_name) {
        throw new Error('the release did not contain an asset list');
      }
      setRelease(data);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause));
    } finally {
      setLoading(false);
    }
  };

  onMount(() => {
    const platform = detectPlatform(navigator);
    setDetected(platform);
    if (platform) setSelected(platform);
    setDetectedArch(detectArch(navigator));
    void loadRelease();
  });

  return (
    <section class="download-picker" aria-label="Release downloads">
      <div class="download-detected">
        <span class="download-dot" aria-hidden="true" />
        <span>
          Detected system: <strong>{PLATFORM_LABELS[detected()] ?? 'unknown'}</strong>
        </span>
        <span class="download-muted">Choose another platform if you are downloading for a different machine.</span>
      </div>

      <div class="download-tabs" role="tablist" aria-label="Operating system">
        <For each={PLATFORMS}>
          {(platform) => (
            <button
              type="button"
              role="tab"
              class={`download-tab ${selected() === platform.id ? 'is-active' : ''}`}
              aria-selected={selected() === platform.id}
              onClick={() => setSelected(platform.id)}
            >
              {platform.label}
            </button>
          )}
        </For>
      </div>

      <Show when={loading()}>
        <p class="download-message">Looking up the latest release…</p>
      </Show>

      <Show when={!loading() && error()}>
        <div class="download-message download-error">
          <p>Could not load the latest release from GitHub ({error()}).</p>
          <a href={RELEASES_PAGE} target="_blank" rel="noopener">Open GitHub releases</a>
        </div>
      </Show>

      <Show when={!loading() && !error() && release()}>
        <div class="download-release">
          <span>Latest release: <strong>v{version()}</strong></span>
          <a href={release().html_url} target="_blank" rel="noopener">Release notes</a>
        </div>

        <Show
          when={currentAssets().length > 0}
          fallback={
            <p class="download-message">
              No installer for this platform is attached to the latest release yet.
            </p>
          }
        >
          <div class="download-links">
            <For each={currentAssets()}>
              {(asset) => (
                <a
                  class="download-link"
                  href={asset.browser_download_url}
                  target="_blank"
                  rel="noopener"
                >
                  <span class="download-link-title">{assetLabel(asset.name, selected())}</span>
                  <span class="download-link-meta">
                    {formatOf(asset.name) || archOf(asset.name).toUpperCase()}
                    {asset.size ? ` · ${formatBytes(asset.size)}` : ''}
                  </span>
                  <span class="download-link-name">{asset.name}</span>
                </a>
              )}
            </For>
          </div>
        </Show>

        <Show when={standaloneMod()}>
          <div class="download-mod">
            <div>
              <strong>Standalone mod zip</strong>
              <p>Extract into the Cult of the Lamb folder for a manual install. Requires the Windows x64 game.</p>
            </div>
            <a
              class="download-mod-link"
              href={standaloneMod().browser_download_url}
              target="_blank"
              rel="noopener"
            >
              {standaloneMod().name}
              {standaloneMod().size ? ` · ${formatBytes(standaloneMod().size)}` : ''}
            </a>
          </div>
        </Show>
      </Show>

      <p class="download-footnote">
        All builds are on the
        <a href={RELEASES_PAGE} target="_blank" rel="noopener">GitHub releases page</a>.
      </p>
    </section>
  );
}
