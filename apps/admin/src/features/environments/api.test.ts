import { describe, expect, it } from 'vitest';
import { isResolved, type ConfigChange } from './api';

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
