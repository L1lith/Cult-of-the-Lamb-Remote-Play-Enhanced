const rawBase = import.meta.env.BASE_URL ?? '/';
// Guard against a host environment variable named BASE_URL replacing Vite's
// configured base; only a path starting with "/" is a valid site base.
const base = typeof rawBase === 'string' && rawBase.startsWith('/') ? rawBase : '/';
const normalized = base.endsWith('/') ? base : `${base}/`;

export function href(path = '') {
  return `${normalized}${String(path).replace(/^\//, '')}`;
}
