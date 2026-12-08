import { describe, expect, it } from 'vitest';
import { codeLeftBehind, isResolved, textPaths, type ConfigChange } from './api';

const change = (patch: Partial<ConfigChange>): ConfigChange => ({
  id: 'dynamic-apps-data/hr/leave_types/k1', kind: 'dynamic-apps-data', key: 'hr/leave_types/k1', label: 'HR · leave_types · Sick leave',
  op: 'delete', before: { name: 'Sick leave' }, after: null, outcome: 'apply', ...patch,
});

describe('isResolved', () => {
  it('holds back a row still pointed at until the reviewer clears the links or leaves it out', () => {
    const referenced = change({ notice: '1 employees record(s) still point at it.' });
    expect(isResolved('m1', referenced, {})).toBe(false);
    expect(isResolved('m1', referenced, { 'm1/dynamic-apps-data/hr/leave_types/k1': 'clear-links' })).toBe(true);
    expect(isResolved('m1', referenced, { 'm1/dynamic-apps-data/hr/leave_types/k1': 'skip' })).toBe(true);
    expect(isResolved('m1', referenced, { 'm1/dynamic-apps-data/hr/leave_types/k1': 'overwrite' })).toBe(false);
  });

  it('lets a clean change through and still asks about a conflict', () => {
    expect(isResolved('m1', change({}), {})).toBe(true);
    expect(isResolved('m1', change({ outcome: 'conflict', conflicts: [{ path: '', ours: 1, theirs: 2 }] }), {})).toBe(false);
  });
});

describe('textPaths', () => {
  it('lists every text setting as a JSON pointer, escaped, and leaves the secrets out', () => {
    expect(
      textPaths({ BaseUrl: 'https://x', n: 3, tags: ['a', 2], 'a/b': { '~c': 'y' }, $secrets: { key: '${{ secrets.K }}' } }),
    ).toEqual(['/BaseUrl', '/tags/0', '/a~1b/~0c']);
  });
});

describe('codeLeftBehind', () => {
  const base = { kind: 'sites', key: 'k', name: 'n', id: 'i', live: 'a', built: 'a', unbuilt: false, drafts: [] as string[] };
  it('names only code with uncommitted drafts or an unbuilt live commit', () => {
    const left = codeLeftBehind([
      base,
      { ...base, key: 'drafts', drafts: ['main'] },
      { ...base, key: 'unbuilt', unbuilt: true },
    ]);
    expect(left.map((s) => s.key)).toEqual(['drafts', 'unbuilt']);
  });
});
