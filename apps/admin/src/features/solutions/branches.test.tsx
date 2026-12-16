import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { api } from '../../lib/api';
import { GitPanel } from '../environments/GitPanel';
import { SolutionScope, type Environment } from '../environments/api';
import { Branches, Requests } from './branches';

vi.mock('../../lib/api', () => ({
  api: { get: vi.fn(), post: vi.fn(), put: vi.fn(), patch: vi.fn(), del: vi.fn() },
}));

const production = {
  id: 'p', name: 'production', order: 0, purpose: 'stage', isProduction: true, laneId: 'p', promotesFrom: [], forkedFrom: null,
  mergesOwnChangesOnly: false, deleteWhenMerged: false, isMember: true, ready: true, setup: null,
  branch: 'production', headCommit: 'abc', branchSources: 'feature/*', autoDeployFrom: null, requiredApprovals: 2,
} as Environment;

const answers: Record<string, unknown> = {
  '/admin/environments/branches': [
    { name: 'production', head: 'a'.repeat(40), environment: 'production', check: null, deploysHere: false, autoDeploys: false },
    { name: 'feature/x', head: 'b'.repeat(40), environment: null, check: 'success', deploysHere: true, autoDeploys: false },
  ],
  '/admin/environments/branches?solution=s1': [],
  '/admin/environments/deploy-requests': [
    { number: 7, title: 'Deploy feature/x into production', url: null, from: 'feature/x', head: 'b'.repeat(40), approvals: 1, required: 2 },
  ],
  '/admin/environments/git/convert': { repository: 'tenant-acme/configuration', cloneUrl: 'https://git/x.git', previewBranches: null, contentInGit: null },
  '/admin/config/mirrors': [],
};

const client = () => new QueryClient({ defaultOptions: { queries: { retry: false } } });

describe('solution branches', () => {
  it('lists branches and deploy requests for the environment on the page, and approves there', async () => {
    vi.mocked(api.get).mockImplementation((path: string) => Promise.resolve(answers[path]) as never);
    vi.mocked(api.post).mockResolvedValue({});
    render(
      <QueryClientProvider client={client()}>
        <Branches env={production} />
        <Requests env={production} />
      </QueryClientProvider>,
    );

    expect(await screen.findByText('feature/x')).toBeInTheDocument();
    expect(await screen.findByText('environments.git.approvals')).toBeInTheDocument();
    expect(vi.mocked(api.get)).toHaveBeenCalledWith('/admin/environments/branches', { headers: { 'X-Dcms-Environment': 'production' } });

    fireEvent.click(screen.getByRole('button', { name: 'environments.git.approve' }));
    await waitFor(() =>
      expect(vi.mocked(api.post)).toHaveBeenCalledWith('/admin/environments/deploy-requests/7/approve', undefined, {
        headers: { 'X-Dcms-Environment': 'production' },
      }),
    );
  });

  it("reads the scoped solution's repository", async () => {
    vi.mocked(api.get).mockImplementation((path: string) => Promise.resolve(answers[path]) as never);
    render(
      <QueryClientProvider client={client()}>
        <SolutionScope.Provider value="s1">
          <Branches env={production} />
        </SolutionScope.Provider>
      </QueryClientProvider>,
    );
    await waitFor(() =>
      expect(vi.mocked(api.get)).toHaveBeenCalledWith('/admin/environments/branches?solution=s1', { headers: { 'X-Dcms-Environment': 'production' } }),
    );
  });

  it("keeps the workspace's git settings on the environment", async () => {
    vi.mocked(api.get).mockImplementation((path: string) => Promise.resolve(answers[path]) as never);
    render(
      <QueryClientProvider client={client()}>
        <GitPanel env={production} />
      </QueryClientProvider>,
    );
    expect(await screen.findByText('git clone https://git/x.git')).toBeInTheDocument();
  });
});
