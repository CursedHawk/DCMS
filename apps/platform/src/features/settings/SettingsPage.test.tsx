import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { renderWithQuery } from '../../test/render';
import type { PlatformSetting } from './api';

const api = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn() }));
vi.mock('../../lib/api', () => ({ platformApi: api }));
vi.mock('sonner', () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

import { SettingsPage } from './SettingsPage';

const setting = (over: Partial<PlatformSetting>): PlatformSetting => ({
  key: 'k', group: 'Security', title: 'T', description: 'D', kind: 'int', default: 5,
  min: 1, max: 10, options: null, value: null, updatedAt: null, updatedBy: null, ...over,
});

const catalogue: PlatformSetting[] = [
  setting({ key: 'security.lockout', title: 'Lockout attempts', description: 'Wrong passwords before lockout.' }),
  setting({
    key: 'signup.domains', group: 'Signup', title: 'Allowed domains', kind: 'list', default: [],
    min: null, max: null, value: ['a.test'], updatedAt: new Date().toISOString(), updatedBy: 'op@test',
  }),
  setting({ key: 'notice.text', group: 'Notice', title: 'Announcement', kind: 'text', default: '', min: null, max: null }),
  setting({ key: 'features.plugins', group: 'Features', title: 'Plugins', kind: 'list', default: [], min: null, max: null, options: ['blog', 'forms'] }),
];

describe('SettingsPage', () => {
  beforeEach(() => {
    api.get.mockReset().mockResolvedValue(catalogue);
    api.put.mockReset().mockResolvedValue(undefined);
  });

  it('groups the settings and shows who changed one', async () => {
    renderWithQuery(<SettingsPage />);
    expect(await screen.findByRole('heading', { name: 'Security' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Signup' })).toBeInTheDocument();
    expect(screen.getByText(/by op@test/)).toBeInTheDocument();
    // The values arrive an effect after the settings do.
    expect(await screen.findByRole('button', { name: 'Save' })).toBeDisabled();
  });

  it('refuses a number outside its range and saves only what changed', async () => {
    renderWithQuery(<SettingsPage />);
    const lockout = await screen.findByLabelText('Lockout attempts');

    fireEvent.change(lockout, { target: { value: '99' } });
    expect(screen.getByText('Between 1 and 10.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Save (1)' })).toBeDisabled();

    fireEvent.change(lockout, { target: { value: '1.5' } });
    expect(screen.getByText('A whole number.')).toBeInTheDocument();

    fireEvent.change(lockout, { target: { value: '3' } });
    fireEvent.change(screen.getByLabelText('Announcement'), { target: { value: 'Maintenance tonight' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save (2)' }));

    await waitFor(() => expect(api.put).toHaveBeenCalledWith('/settings', {
      values: { 'security.lockout': 3, 'notice.text': 'Maintenance tonight' },
    }));
  });

  it('resets a list to the default and checks list entries against the options', async () => {
    renderWithQuery(<SettingsPage />);
    fireEvent.click(await screen.findByRole('button', { name: 'Reset Allowed domains to the default' }));

    fireEvent.change(screen.getByLabelText('Plugins'), { target: { value: 'blog\nchat' } });
    expect(screen.getByText('Only: blog, forms.')).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Plugins'), { target: { value: 'blog\n forms ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save (2)' }));

    await waitFor(() => expect(api.put).toHaveBeenCalledWith('/settings', {
      values: { 'signup.domains': null, 'features.plugins': ['blog', 'forms'] },
    }));
  });

  it('says so when there is nothing to set', async () => {
    api.get.mockResolvedValue([]);
    renderWithQuery(<SettingsPage />);
    expect(await screen.findByText('No settings')).toBeInTheDocument();
  });
});
