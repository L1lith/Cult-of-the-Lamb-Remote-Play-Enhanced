import test from 'node:test';
import assert from 'node:assert/strict';

import {
  FEATURE_LABELS,
  VALID_STATES,
  capabilityCounts,
  featureLabel,
  parseCapabilities,
} from '../src/lib/config.js';

test('every known feature has a label and a valid state name', () => {
  for (const [id, label] of Object.entries(FEATURE_LABELS)) {
    assert.equal(typeof id, 'string');
    assert.ok(label.length > 0, `${id} has no label`);
    assert.equal(featureLabel(id), label);
  }

  assert.deepEqual(VALID_STATES, ['active', 'degraded', 'unavailable']);
});

test('unknown feature ids fall back to the id', () => {
  assert.equal(featureLabel('mystery'), 'mystery');
});

test('capability reports are validated and normalized', () => {
  const report = parseCapabilities(JSON.stringify({
    modVersion: '0.4.0',
    maxPlayers: 4,
    cotlmpPresent: false,
    unityVersion: '2022.3.62f2',
    assemblyVersion: '0.0.0.0',
    knownBuild: false,
    features: [
      { id: 'four-players', state: 'active', reason: 'four slots' },
      { id: 'per-player-hud', state: 'unavailable', reason: 'two heart groups' },
      { id: 'mystery', state: 'exploded', reason: 'unknown' },
    ],
  }));

  assert.equal(report.ok, true);
  assert.equal(report.modVersion, '0.4.0');
  assert.equal(report.maxPlayers, 4);
  assert.equal(report.cotlmpPresent, false);
  assert.equal(report.unityVersion, '2022.3.62f2');
  assert.equal(report.knownBuild, false);
  assert.equal(report.features[2].state, 'unavailable');
  assert.deepEqual(capabilityCounts(report), {
    active: 1,
    degraded: 0,
    unavailable: 2,
  });

  const broken = parseCapabilities('{ nope');
  assert.equal(broken.ok, false);
  assert.match(broken.error, /Invalid capability report/);

  const missing = parseCapabilities('');
  assert.equal(missing.ok, false);
  assert.equal(missing.error, null);
});

test('an empty or malformed report never throws', () => {
  for (const input of [null, undefined, '[]', '"text"', '{}']) {
    const report = parseCapabilities(input);
    assert.equal(typeof report.ok, 'boolean');
  }
});
