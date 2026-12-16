import { describe, expect, it } from 'vitest';
import type { Environment, Environments } from './api';
import { lanesOf, placeOf } from './lanes';

const env = (id: string, name: string, order: number, laneId: string, extra: Partial<Environment> = {}) =>
  ({ id, name, order, laneId, purpose: 'stage', isProduction: id === 'w', promotesFrom: [], forkedFrom: null, isMember: true, ready: true, ...extra }) as Environment;

const data: Environments = {
  enabled: true,
  workspaceId: 'w',
  lanes: [
    { id: 'w', name: 'Main', color: 'harbor', order: 0, isMain: true },
    { id: 'hr', name: 'HR', color: 'lagoon', order: 1, isMain: false },
  ],
  environments: [
    env('w', 'production', 0, 'w'),
    env('d', 'development', -1, 'w'),
    env('f', 'dev-fix', -1, 'w', { purpose: 'feature', forkedFrom: 'd' }),
    env('f2', 'dev-fix-2', -1, 'w', { purpose: 'feature', forkedFrom: 'f' }),
    env('h1', 'hr-dev', -1, 'hr'),
    env('h2', 'hr-live', 0, 'hr'),
  ],
};

describe('lanes', () => {
  it('groups stages front to live and hangs temporary environments under their stage', () => {
    const [main, hr] = lanesOf(data);
    expect(main.stages.map((s) => s.name)).toEqual(['development', 'production']);
    expect(main.temporary.get('d')?.map((s) => s.name)).toEqual(['dev-fix', 'dev-fix-2']);
    expect(hr.stages.map((s) => s.name)).toEqual(['hr-dev', 'hr-live']);
  });

  it('says where an environment is', () => {
    expect(placeOf(data, 'hr-live')).toMatchObject({ index: 1, count: 2, live: true, temporary: false });
    expect(placeOf(data, 'dev-fix-2')).toMatchObject({ index: 0, temporary: true, live: false });
    expect(placeOf(data, 'dev-fix-2')?.stage.name).toBe('development');
  });

  it('puts everything in the main lane when the server sends no lanes', () => {
    const [main] = lanesOf({ ...data, lanes: [] });
    expect(main.stages.map((s) => s.name)).toEqual(['development', 'hr-dev', 'hr-live', 'production']);
  });
});
