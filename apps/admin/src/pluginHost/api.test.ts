import { describe, expect, it } from 'vitest';
import { moduleFor, type PluginUiInfo } from './api';

const current = { kind: 'builtin', key: 'Dcms.Plugins.Forms' } as const;
const older = {
  kind: 'url',
  url: '/api/admin/plugin-ui/assets/forms%401.4.0/index.js',
  css: null,
} as const;
const plugin: PluginUiInfo = {
  pluginId: 'forms',
  name: 'Forms',
  icon: null,
  version: '2.0.0',
  source: 'builtin',
  module: current,
  versions: [
    { version: '1.4.0', module: older },
    { version: '0.9.0', module: null },
  ],
  screens: [],
  instances: [
    { id: 'a', slug: 'new', name: 'New', enabled: true, version: '2.0.0', build: '2.0.0' },
    { id: 'b', slug: 'old', name: 'Old', enabled: true, version: '1.2.0', build: '1.4.0' },
    { id: 'c', slug: 'oldest', name: 'Oldest', enabled: true, version: '0.9.0', build: '0.9.0' },
  ],
};

describe('moduleFor (ADR 0047)', () => {
  it('gives an app on an older build that build’s screens', () => {
    expect(moduleFor(plugin, 'b')).toBe(older);
  });
  it('falls back to the current screens when the older build brought none, and outside an app', () => {
    expect(moduleFor(plugin, 'c')).toBe(current);
    expect(moduleFor(plugin, 'a')).toBe(current);
    expect(moduleFor(plugin, null)).toBe(current);
  });
});
