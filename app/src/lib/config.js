/**
 * Capability report model for the Remote Play Enhanced app.
 *
 * The mod's settings live in-game (pause menu -> MOD SETTINGS) and are stored
 * in its own config.cfg, so this module no longer carries a config schema,
 * parser or writer. What remains is the report the mod writes on launch, which
 * the app only displays.
 *
 * No framework imports here: this module is exercised by node:test.
 */

export const FEATURE_LABELS = {
  'four-players': 'Four players',
  'per-player-hud': 'Per-player HUD',
  'dynamic-split-screen': 'Dynamic split screen',
  'dialogue-no-freeze': 'Dialogue no-freeze',
  'intro-skip': 'Intro skip',
  'telemetry-disabled': 'No crash/analytics upload',
  'local-follower-interaction': 'Local follower interaction',
  'split-camera-guard': 'Split camera guard',
  'split-area-culling': 'Load visible split areas',
  'bulk-tithes': 'Bulk tithes',
  'coop-land-purchase': 'Co-op land purchases',
  'in-game-settings': 'In-game settings menu',
  'pause-holds-players': 'Pause holds players',
  'interaction-access': 'Split-screen interaction access',
  'follower-auto-levelup': 'Automatic follower level-ups',
  'upgrade-tree': 'Upgrade tree chains and free unlocks',
};

export const VALID_STATES = ['active', 'degraded', 'unavailable'];

export function parseCapabilities(text) {
  const raw = String(text ?? '').trim();
  if (!raw) return { ok: false, error: null };

  let data;
  try {
    data = JSON.parse(raw);
  } catch (error) {
    return { ok: false, error: `Invalid capability report: ${error.message}` };
  }

  if (!data || typeof data !== 'object' || Array.isArray(data)) {
    return { ok: false, error: 'Capability report is not an object.' };
  }

  const features = (Array.isArray(data.features) ? data.features : [])
    .filter((feature) => feature && typeof feature.id === 'string')
    .map((feature) => ({
      id: feature.id,
      state: VALID_STATES.includes(feature.state) ? feature.state : 'unavailable',
      reason: typeof feature.reason === 'string' ? feature.reason : '',
    }));

  return {
    ok: true,
    modVersion: typeof data.modVersion === 'string' ? data.modVersion : 'unknown',
    maxPlayers: Number.isInteger(data.maxPlayers)
      ? data.maxPlayers
      : (Number.isInteger(data.playerCount) ? data.playerCount : null),
    cotlmpPresent: data.cotlmpPresent === true,
    unityVersion: typeof data.unityVersion === 'string' ? data.unityVersion : null,
    assemblyVersion: typeof data.assemblyVersion === 'string' ? data.assemblyVersion : null,
    knownBuild: typeof data.knownBuild === 'boolean' ? data.knownBuild : null,
    features,
  };
}

export function featureLabel(id) {
  return FEATURE_LABELS[id] ?? id;
}

export function capabilityCounts(capabilities) {
  const counts = { active: 0, degraded: 0, unavailable: 0 };
  if (!capabilities?.ok) return counts;

  for (const feature of capabilities.features) {
    if (counts[feature.state] !== undefined) counts[feature.state] += 1;
  }
  return counts;
}
