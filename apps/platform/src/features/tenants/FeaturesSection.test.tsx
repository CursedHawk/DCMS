import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { me, renderWithQuery } from '../../test/render';
import type { TenantFeature } from './api';

const api = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn(), post: vi.fn() }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('../../lib/api', () => ({ platformApi: api }));
vi.mock('sonner', () => ({ toast }));

import { FeaturesSection } from './FeaturesSection';

const features: TenantFeature[] = [
  { key: 'ai.enabled', title: 'AI', description: 'The assistant and agents.', kind: 'bool', choices: null, default: true, value: null },
  { key: 'plugins.allowed', title: 'Plugins', description: 'Which plugins.', kind: 'list',
    choices: [{ value: 'blog', label: 'Blog' }, { value: 'forms', label: 'Forms' }], default: ['blog'], value: null },
];

function serve(permissions: string[], rows: TenantFeature[] | Error = features) {
  api.get.mockImplementation((path: string) =>
    path === '/me' ? Promise.resolve(me(...permissions))
      : rows instanceof Error ? Promise.reject(rows) : Promise.resolve(rows));
}

describe('FeaturesSection', () => {
  beforeEach(() => {
    api.get.mockReset();
    api.put.mockReset().mockResolvedValue({ appsSwitchedOff: 1, appsSwitchedOn: 0 });
    toast.success.mockReset();
  });

  it('sets a workspace’s own value for a yes/no and a list feature, and says which apps switched', async () => {
    serve(['platform:tenants:write']);
    renderWithQuery(<FeaturesSection tenantId="t1" />);

    expect(await screen.findByText('Follow the platform (Yes)')).toBeInTheDocument();
    expect(screen.getByText('Follow the platform (Blog)')).toBeInTheDocument();
    const save = await screen.findByRole('button', { name: 'Save features' });
    expect(save).toBeDisabled();

    fireEvent.click(screen.getByLabelText('AI: follow the platform'));
    fireEvent.click(screen.getByLabelText('AI'));
    fireEvent.click(screen.getByLabelText('Plugins: follow the platform'));
    fireEvent.click(screen.getByLabelText('Forms'));
    fireEvent.click(screen.getByLabelText('Blog'));
    fireEvent.click(save);

    await waitFor(() => expect(api.put).toHaveBeenCalledWith('/tenants/t1/features', {
      overrides: { 'ai.enabled': false, 'plugins.allowed': ['forms'] },
    }));
    await waitFor(() => expect(toast.success).toHaveBeenCalledWith('Saved: 1 app(s) switched off, 0 back on'));
  });

  it('goes back to following the platform', async () => {
    serve(['platform:tenants:write'], [{ ...features[0], value: false }]);
    api.put.mockResolvedValue({ appsSwitchedOff: 0, appsSwitchedOn: 0 });
    renderWithQuery(<FeaturesSection tenantId="t1" />);

    const follow = await screen.findByLabelText('AI: follow the platform');
    // Until the saved value and the permissions are in, the box is ticked or disabled.
    await waitFor(() => expect(follow).not.toBeChecked());
    await waitFor(() => expect(follow).toBeEnabled());
    fireEvent.click(follow);
    fireEvent.click(screen.getByRole('button', { name: 'Save features' }));

    await waitFor(() => expect(api.put).toHaveBeenCalledWith('/tenants/t1/features', { overrides: {} }));
    await waitFor(() => expect(toast.success).toHaveBeenCalledWith('Saved'));
  });

  it('is read-only without the write permission and says when nothing loaded', async () => {
    serve(['platform:tenants:read']);
    const { unmount } = renderWithQuery(<FeaturesSection tenantId="t1" />);
    expect(await screen.findByLabelText('AI: follow the platform')).toBeDisabled();
    expect(screen.queryByRole('button', { name: 'Save features' })).not.toBeInTheDocument();
    unmount();

    serve([], new Error('boom'));
    renderWithQuery(<FeaturesSection tenantId="t1" />);
    expect(await screen.findByText('The features could not be loaded.')).toBeInTheDocument();
  });
});
