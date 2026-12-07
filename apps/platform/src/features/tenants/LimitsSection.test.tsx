import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { me, renderWithQuery } from '../../test/render';
import type { TenantLimit } from './api';

const api = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn(), post: vi.fn() }));
vi.mock('../../lib/api', () => ({ platformApi: api }));
vi.mock('sonner', () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

import { LimitsSection } from './LimitsSection';

const limits: TenantLimit[] = [
  { key: 'sites.max', group: 'Sites', title: 'Sites', description: 'Sites in the workspace.', unit: 'sites',
    default: 10, min: 1, max: 100, value: null, used: 3 },
  { key: 'ai.turns', group: 'AI', title: 'Agent turns', description: 'Per run.', unit: 'turns',
    default: null, min: 1, max: 500, value: 50, used: null },
];

function serve(permissions: string[], rows: TenantLimit[] | Error = limits) {
  api.get.mockImplementation((path: string) =>
    path === '/me' ? Promise.resolve(me(...permissions))
      : rows instanceof Error ? Promise.reject(rows) : Promise.resolve(rows));
}

describe('LimitsSection', () => {
  beforeEach(() => {
    api.get.mockReset();
    api.put.mockReset().mockResolvedValue(undefined);
  });

  it('shows use against the effective limit and saves the whole set of overrides', async () => {
    serve(['platform:tenants:write']);
    renderWithQuery(<LimitsSection tenantId="t1" />);

    expect(await screen.findByText(/3 used of 10/)).toBeInTheDocument();
    const save = await screen.findByRole('button', { name: 'Save limits' });
    expect(save).toBeDisabled();

    fireEvent.change(screen.getByLabelText('Sites'), { target: { value: '500' } });
    expect(screen.getByLabelText('Sites')).toHaveAttribute('aria-invalid', 'true');
    expect(save).toBeDisabled();

    fireEvent.change(screen.getByLabelText('Sites'), { target: { value: '20' } });
    fireEvent.click(screen.getByRole('button', { name: 'Reset Agent turns to the default' }));
    fireEvent.click(save);

    await waitFor(() => expect(api.put).toHaveBeenCalledWith('/tenants/t1/limits', {
      overrides: { 'sites.max': 20, 'ai.turns': null },
    }));
  });

  it('is read-only without the write permission', async () => {
    serve(['platform:tenants:read']);
    renderWithQuery(<LimitsSection tenantId="t1" />);
    expect(await screen.findByLabelText('Sites')).toBeDisabled();
    expect(screen.queryByRole('button', { name: 'Save limits' })).not.toBeInTheDocument();
  });

  it('says when the limits could not be loaded', async () => {
    serve([], new Error('boom'));
    renderWithQuery(<LimitsSection tenantId="t1" />);
    expect(await screen.findByText('The limits could not be loaded.')).toBeInTheDocument();
  });
});
