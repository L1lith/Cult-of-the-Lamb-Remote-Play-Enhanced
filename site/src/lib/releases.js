export const REPO = 'L1lith/Cult-of-the-Lamb-Remote-Play-Enhanced';
export const RELEASES_PAGE = `https://github.com/${REPO}/releases`;
export const LATEST_RELEASE_API = `https://api.github.com/repos/${REPO}/releases/latest`;

export function detectPlatform(navigatorLike) {
  const data = navigatorLike?.userAgentData;
  const value = [
    data?.platform ?? '',
    navigatorLike?.platform ?? '',
    navigatorLike?.userAgent ?? '',
  ].join(' ');
  if (/win/i.test(value)) return 'windows';
  if (/mac/i.test(value) && !/iphone|ipad/i.test(value)) return 'macos';
  if (/linux|x11/i.test(value)) return 'linux';
  return null;
}

export function detectArch(navigatorLike) {
  const architecture = navigatorLike?.userAgentData?.architecture?.toLowerCase() ?? '';
  if (architecture === 'arm') return 'arm64';
  if (architecture === 'x86') return 'x64';
  return 'unknown';
}

export function platformOf(name) {
  if (/\.(exe|msi)$/i.test(name)) return 'windows';
  if (/\.dmg$/i.test(name)) return 'macos';
  if (/\.(appimage|deb|rpm)$/i.test(name)) return 'linux';
  return null;
}

export function archOf(name) {
  if (/aarch64|arm64/i.test(name)) return 'arm64';
  if (/x64|x86_64|amd64/i.test(name)) return 'x64';
  return 'unknown';
}

export function formatOf(name) {
  const match = name.match(/\.(exe|msi|dmg|appimage|deb|rpm)$/i);
  return match ? match[1].toUpperCase() : '';
}

export function formatBytes(bytes) {
  if (!bytes) return '';
  const units = ['B', 'KB', 'MB', 'GB'];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${value >= 10 || unit === 0 ? Math.round(value) : value.toFixed(1)} ${units[unit]}`;
}

function formatOrder(name) {
  if (/\.(exe|dmg|appimage)$/i.test(name)) return 0;
  if (/\.(msi|deb)$/i.test(name)) return 1;
  if (/\.rpm$/i.test(name)) return 2;
  return 9;
}

export function assetLabel(name, platform) {
  const arm = archOf(name) === 'arm64';
  if (platform === 'windows') return /\.exe$/i.test(name) ? 'Windows installer' : 'Windows MSI';
  if (platform === 'macos') return arm ? 'macOS (Apple Silicon)' : 'macOS (Intel)';
  if (/\.appimage$/i.test(name)) return arm ? 'Linux AppImage (ARM64)' : 'Linux AppImage';
  if (/\.deb$/i.test(name)) return arm ? 'Debian package (ARM64)' : 'Debian package';
  return arm ? 'RPM package (ARM64)' : 'RPM package';
}

export function assetsForPlatform(release, platform, preferredArch = 'unknown') {
  const assets = Array.isArray(release?.assets) ? release.assets : [];
  const preferred = preferredArch === 'unknown' ? 'x64' : preferredArch;
  return assets
    .filter((asset) => !/\.sig$/i.test(asset.name) && platformOf(asset.name) === platform)
    .sort((left, right) => {
      const order = formatOrder(left.name) - formatOrder(right.name);
      if (order !== 0) return order;
      const leftPreferred = archOf(left.name) === preferred ? 1 : 0;
      const rightPreferred = archOf(right.name) === preferred ? 1 : 0;
      return rightPreferred - leftPreferred || left.name.localeCompare(right.name);
    });
}

export function standaloneModAsset(release) {
  const assets = Array.isArray(release?.assets) ? release.assets : [];
  return assets.find((asset) => /RemotePlayEnhanced\.zip$/i.test(asset.name)) ?? null;
}

export function releaseVersion(tagName) {
  return String(tagName ?? '').replace(/^app-v/, '');
}
