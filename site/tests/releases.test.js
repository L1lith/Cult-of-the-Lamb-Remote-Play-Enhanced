import test from 'node:test';
import assert from 'node:assert/strict';

import {
  archOf,
  assetLabel,
  assetsForPlatform,
  detectPlatform,
  formatOf,
  platformOf,
  releaseVersion,
  standaloneModAsset,
} from '../src/lib/releases.js';

const release = {
  tag_name: 'app-v0.2.0',
  assets: [
    { name: 'RemotePlayEnhanced_0.2.0_x64-setup.exe', size: 10, browser_download_url: 'https://example.test/win.exe' },
    { name: 'RemotePlayEnhanced_0.2.0_x64_en-US.msi', size: 11, browser_download_url: 'https://example.test/win.msi' },
    { name: 'RemotePlayEnhanced_0.2.0_aarch64.dmg', size: 12, browser_download_url: 'https://example.test/mac-arm.dmg' },
    { name: 'RemotePlayEnhanced_0.2.0_x64.dmg', size: 13, browser_download_url: 'https://example.test/mac-x64.dmg' },
    { name: 'RemotePlayEnhanced_0.2.0_amd64.AppImage', size: 14, browser_download_url: 'https://example.test/linux.AppImage' },
    { name: 'RemotePlayEnhanced_0.2.0_aarch64.AppImage', size: 15, browser_download_url: 'https://example.test/linux-arm.AppImage' },
    { name: 'RemotePlayEnhanced_0.2.0_x64-setup.exe.sig', size: 3, browser_download_url: 'https://example.test/sig' },
    { name: 'latest.json', size: 1, browser_download_url: 'https://example.test/latest.json' },
    { name: 'RemotePlayEnhanced.zip', size: 16, browser_download_url: 'https://example.test/mod.zip' },
  ],
};

test('platform and file formats are classified', () => {
  assert.equal(platformOf('app.exe'), 'windows');
  assert.equal(platformOf('app.msi'), 'windows');
  assert.equal(platformOf('app.dmg'), 'macos');
  assert.equal(platformOf('app.AppImage'), 'linux');
  assert.equal(platformOf('app.deb'), 'linux');
  assert.equal(platformOf('latest.json'), null);
  assert.equal(formatOf('app.AppImage'), 'APPIMAGE');
  assert.equal(archOf('app_x64.dmg'), 'x64');
  assert.equal(archOf('app_aarch64.dmg'), 'arm64');
});

test('assets for a platform exclude signatures and prefer the detected arch', () => {
  const windows = assetsForPlatform(release, 'windows', 'x64');
  assert.deepEqual(windows.map((asset) => asset.name), [
    'RemotePlayEnhanced_0.2.0_x64-setup.exe',
    'RemotePlayEnhanced_0.2.0_x64_en-US.msi',
  ]);
  const macArm = assetsForPlatform(release, 'macos', 'arm64');
  assert.equal(macArm[0].name, 'RemotePlayEnhanced_0.2.0_aarch64.dmg');
  assert.equal(assetLabel(macArm[0].name, 'macos'), 'macOS (Apple Silicon)');
  const linuxArm = assetsForPlatform(release, 'linux', 'arm64');
  assert.equal(linuxArm[0].name, 'RemotePlayEnhanced_0.2.0_aarch64.AppImage');
});

test('standalone mod zip and release tag are discovered', () => {
  assert.equal(standaloneModAsset(release).name, 'RemotePlayEnhanced.zip');
  assert.equal(standaloneModAsset({ assets: [] }), null);
  assert.equal(releaseVersion('app-v0.2.0'), '0.2.0');
});

test('platform detection covers desktop systems', () => {
  assert.equal(detectPlatform({ userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)' }), 'windows');
  assert.equal(detectPlatform({ userAgent: 'Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0)' }), 'macos');
  assert.equal(detectPlatform({ userAgent: 'Mozilla/5.0 (X11; Linux x86_64)' }), 'linux');
  assert.equal(detectPlatform({ userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_0)' }), null);
});
