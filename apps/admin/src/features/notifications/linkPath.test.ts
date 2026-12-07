import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { Environments } from '../environments/api';
import { hrefOf, openNotification, placeOf } from './linkPath';

const switchEnvironment = vi.hoisted(() => vi.fn());
const current = vi.hoisted(() => ({ name: null as string | null }));
vi.mock('../../tenants', () => ({ switchEnvironment, getCurrentEnvironment: () => current.name }));

const env = (id: string, name: string, isProduction = false) => ({ id, name, isProduction }) as Environments['environments'][number];
const environments = { enabled: true, workspaceId: 'w', environments: [env('w', 'production', true), env('d', 'development')] } as Environments;

describe('notifications across environments', () => {
  beforeEach(() => {
    switchEnvironment.mockReset();
    current.name = null;
  });

  it('names where it happened only once the workspace has more than production', () => {
    expect(placeOf({ environmentId: 'd' }, environments)).toEqual({ name: 'development', isProduction: false, here: false });
    expect(placeOf({ environmentId: 'w' }, environments)).toEqual({ name: 'production', isProduction: true, here: true });
    expect(placeOf({ environmentId: 'd' }, { ...environments, enabled: false })).toBeNull();
    expect(placeOf({ environmentId: 'gone' }, environments)).toBeNull();
  });

  it('opens another environment’s by switching to it, onto its link, once it is marked read', async () => {
    const navigate = vi.fn();
    let read = false;
    const marked = new Promise<void>((resolve) => setTimeout(() => { read = true; resolve(); }, 1));
    await openNotification({ environmentId: 'd', linkPath: '/content/0b1c2d3e-0000-4000-8000-000000000001' }, environments, navigate, marked);
    expect(read).toBe(true);
    expect(switchEnvironment).toHaveBeenCalledWith('development', '/content?instance=0b1c2d3e-0000-4000-8000-000000000001');
    expect(navigate).not.toHaveBeenCalled();

    // Production's, from development: production is the switcher's null.
    current.name = 'development';
    await openNotification({ environmentId: 'w', linkPath: '/sites/1' }, environments, navigate);
    expect(switchEnvironment).toHaveBeenLastCalledWith(null, '/sites/1');
  });

  it('opens this environment’s in place', async () => {
    const navigate = vi.fn();
    await openNotification({ environmentId: 'w', linkPath: '/media' }, environments, navigate);
    expect(navigate).toHaveBeenCalledWith({ to: '/media', search: {} });
    expect(switchEnvironment).not.toHaveBeenCalled();
    expect(hrefOf('/forms?form=a b')).toBe('/forms?form=a+b');
  });
});
