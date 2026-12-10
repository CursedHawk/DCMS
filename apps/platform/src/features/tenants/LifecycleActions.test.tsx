import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { me, renderWithQuery } from '../../test/render';
import type { CreatedTenant, TenantRow } from './api';

const api = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn(), post: vi.fn(), patch: vi.fn() }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
const navigate = vi.hoisted(() => vi.fn());
vi.mock('../../lib/api', () => ({ platformApi: api }));
vi.mock('sonner', () => ({ toast }));
vi.mock('@tanstack/react-router', () => ({ useNavigate: () => navigate }));

import { CreateTenant, LifecycleActions } from './LifecycleActions';

const tenant: TenantRow = {
  tenantId: 't1', slug: 'acme', name: 'Acme', status: 'Active', createdAt: null, members: 2, domains: 1, verifiedDomains: 1,
  sites: 2, contentItems: 0, publishedItems: 0, mediaAssets: 0, enabledPlugins: 0, visitorAccounts: 0, formSubmissions: 0,
  storageBytes: 0, quotaBytes: 0, usageBytes: 0, workspaceId: null, environment: null, deletionScheduledAt: null, purgeAt: null,
};

const operator = (...permissions: string[]) =>
  api.get.mockImplementation((path: string) => Promise.resolve(path === '/me' ? me(...permissions) : path === '/solutions' ? [] : { domains: [], members: [], plugins: [] }));

describe('LifecycleActions', () => {
  beforeEach(() => {
    api.get.mockReset();
    api.post.mockReset();
    api.patch.mockReset().mockResolvedValue({ name: 'Acme Ltd' });
    toast.success.mockReset();
  });

  it('renames a workspace', async () => {
    operator('platform:tenants:write');
    renderWithQuery(<LifecycleActions tenant={tenant} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Rename' }));
    expect(screen.queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument();
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: '  Acme Ltd ' } });
    fireEvent.click(screen.getAllByRole('button', { name: 'Rename' }).at(-1)!);

    await waitFor(() => expect(api.patch).toHaveBeenCalledWith('/tenants/t1', { name: 'Acme Ltd' }));
    await waitFor(() => expect(toast.success).toHaveBeenCalledWith('Renamed'));
  });

  it('deletes a workspace once its slug is typed, saying how much goes with it', async () => {
    operator('platform:tenants:lifecycle');
    api.post.mockResolvedValue({ purgeAt: '2027-01-07T00:00:00Z' });
    renderWithQuery(<LifecycleActions tenant={tenant} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Delete' }));
    expect(screen.getByText(/2 sites included/)).toBeInTheDocument();
    const confirm = screen.getByRole('button', { name: 'Delete workspace' });
    expect(confirm).toBeDisabled();
    fireEvent.change(screen.getByPlaceholderText('acme'), { target: { value: 'acme' } });
    fireEvent.click(confirm);

    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/tenants/t1/schedule-deletion'));
    await waitFor(() => expect(toast.success).toHaveBeenCalledWith(expect.stringMatching(/^acme is deleted; it will be purged on /)));
  });

  it('restores a deleted workspace, and offers nothing else for it', async () => {
    operator('platform:tenants:lifecycle', 'platform:tenants:write');
    api.post.mockResolvedValue(undefined);
    renderWithQuery(<LifecycleActions tenant={{ ...tenant, deletionScheduledAt: '2026-12-01T00:00:00Z' }} />);

    fireEvent.click(await screen.findByRole('button', { name: 'Restore' }));
    expect(screen.queryByRole('button', { name: 'Rename' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Transfer' })).not.toBeInTheDocument();
    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/tenants/t1/restore'));
    await waitFor(() => expect(toast.success).toHaveBeenCalledWith('acme will not be purged. It stays suspended until resumed.'));
  });

  it('opens the transfer dialog with the workspace’s members', async () => {
    operator('platform:tenants:lifecycle');
    renderWithQuery(<LifecycleActions tenant={tenant} />);
    fireEvent.click(await screen.findByRole('button', { name: 'Transfer' }));
    expect(await screen.findByText('Transfer acme')).toBeInTheDocument();
    expect(screen.getAllByRole('button', { name: 'Transfer' }).at(-1)).toBeDisabled();
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByText('Transfer acme')).not.toBeInTheDocument());
  });
});

describe('CreateTenant', () => {
  const created: CreatedTenant = {
    tenantId: 't9', slug: 'beta', name: 'Beta', ownerEmail: 'owner@beta.test',
    invitationLink: 'https://admin.test/invite/abc', invitationExpiresAt: '2026-12-14T00:00:00Z',
  };

  beforeEach(() => {
    api.get.mockReset();
    api.post.mockReset().mockResolvedValue(created);
    navigate.mockReset();
  });

  it('is not offered without the lifecycle permission', async () => {
    operator('platform:tenants:write');
    const { container } = renderWithQuery(<CreateTenant />);
    await waitFor(() => expect(api.get).toHaveBeenCalled());
    expect(container).toBeEmptyDOMElement();
  });

  it('creates a workspace from a valid slug and an owner, then shows the invitation', async () => {
    operator('platform:tenants:lifecycle');
    renderWithQuery(<CreateTenant />);

    fireEvent.click(await screen.findByRole('button', { name: 'Create workspace' }));
    const create = screen.getByRole('button', { name: 'Create' });
    fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'Beta' } });
    fireEvent.change(screen.getByLabelText('Slug'), { target: { value: 'Not A Slug' } });
    expect(screen.getByLabelText('Slug')).toHaveAttribute('aria-invalid', 'true');
    fireEvent.change(screen.getByLabelText('Slug'), { target: { value: 'BETA' } });
    fireEvent.change(screen.getByLabelText('Owner’s email'), { target: { value: 'owner@beta.test' } });
    fireEvent.click(create);

    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/tenants', { name: 'Beta', slug: 'beta', ownerEmail: 'owner@beta.test' }));
    expect(await screen.findByText('beta created')).toBeInTheDocument();
    expect(screen.getByText('https://admin.test/invite/abc')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Open workspace' }));
    expect(navigate).toHaveBeenCalledWith({ to: '/tenants/$tenantId', params: { tenantId: 't9' } });
  });
});
