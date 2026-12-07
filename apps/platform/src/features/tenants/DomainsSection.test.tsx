import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { me, renderWithQuery } from '../../test/render';
import type { DnsCheck, TenantDomain, TenantEnvironment } from './api';

const api = vi.hoisted(() => ({ get: vi.fn(), put: vi.fn(), post: vi.fn() }));
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }));
vi.mock('../../lib/api', () => ({ platformApi: api }));
vi.mock('sonner', () => ({ toast }));

import { DomainsSection } from './DomainsSection';

const env = (over: Partial<TenantEnvironment>): TenantEnvironment => ({
  id: 'prod', name: 'Production', order: 0, purpose: 'stage', isProduction: true, ready: true, forkedFrom: null,
  promotesFrom: [], createdAt: '2026-11-01T00:00:00Z', sites: 1, domains: 1, apps: 0, liveFunctionApps: 0, ...over,
});
const production = env({});
const staging = env({ id: 'stg', name: 'Staging', isProduction: false });

const domain = (over: Partial<TenantDomain>, certificate: Partial<TenantDomain['certificate']> = {}): TenantDomain => ({
  id: 'd1', hostname: 'shop.example.com', environment: { id: 'prod', name: 'Production' }, kind: 'custom', primary: true,
  branch: null, createdAt: '2026-11-01T00:00:00Z', verifiedAt: '2026-11-02T00:00:00Z', txt: null,
  site: { id: 's1', name: 'Shop' }, notServing: null,
  certificate: { state: 'own', coveredBy: null, source: 'Acme', issuer: "Let's Encrypt", notAfter: '2027-02-01T00:00:00Z',
    lastError: null, failures: 0, reissueRequested: false, ...certificate },
  ...over,
});

const domains: TenantDomain[] = [
  domain({}),
  domain({ id: 'd2', hostname: 'abc.dcms.test', kind: 'provided', primary: false, site: null, notServing: 'unlinked' },
    { state: 'wildcard', coveredBy: '*.dcms.test', source: null, issuer: null, notAfter: null }),
  domain({ id: 'd3', hostname: 'new.example.com', primary: false, verifiedAt: null, notServing: 'unverified',
    txt: { name: '_dcms.new.example.com', value: 'dcms-verify=abc' }, site: { id: 's2', name: null }, branch: 'next' },
  { state: 'none', source: null, issuer: null, notAfter: null }),
  domain({ id: 'd4', hostname: 'broken.example.com', primary: false, environment: { id: 'stg', name: 'Staging' } },
    { state: 'none', lastError: 'rate limited', failures: 3, reissueRequested: true }),
];

function serve(permissions: string[], rows = domains) {
  api.get.mockImplementation((path: string) =>
    Promise.resolve(path === '/me' ? me(...permissions)
      : path.includes('?environment=') ? rows.filter((d) => d.environment.id === 'prod') : rows));
}

describe('DomainsSection', () => {
  beforeEach(() => {
    api.get.mockReset();
    api.post.mockReset();
    toast.success.mockReset();
  });

  it('gives each domain the status that matters most, and lists every environment on request', async () => {
    serve([]);
    renderWithQuery(<DomainsSection tenantId="t1" environment={production} />);

    expect(await screen.findByText('Serving')).toBeInTheDocument();
    expect(screen.getByText('Not serving: not linked to a site')).toBeInTheDocument();
    expect(screen.getByText('Pending DNS')).toBeInTheDocument();
    expect(screen.getByText(/covered by \*\.dcms\.test/)).toBeInTheDocument();
    expect(screen.getByText(/Serves a deleted site \(branch next\)/)).toBeInTheDocument();
    expect(screen.queryByText('broken.example.com')).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'All environments' }));
    expect(await screen.findByText('Certificate failing')).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Staging' })).toBeInTheDocument();
    expect(api.get).toHaveBeenCalledWith('/tenants/t1/domains');
  });

  it('opens a domain: its TXT record, a DNS check and a certificate reissue', async () => {
    serve(['platform:certificates:manage']);
    api.post.mockImplementation((path: string) => Promise.resolve(path.endsWith('/dns-check')
      ? ({ checkedAt: new Date().toISOString(), addresses: ['203.0.113.9'], platformAddresses: ['198.51.100.1'],
          pointsHere: false, cnames: ['a.example.com', 'b.example.com'],
          txt: { name: '_dcms', expected: 'x', found: ['y'], matches: false } } satisfies DnsCheck)
      : undefined));
    renderWithQuery(<DomainsSection tenantId="t1" environment={production} />);

    fireEvent.click(await screen.findByText('new.example.com'));
    expect(screen.getByText('dcms-verify=abc')).toBeInTheDocument();
    expect(screen.getByText(/None yet/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Reissue certificate' })).not.toBeInTheDocument();

    fireEvent.click(screen.getByText('shop.example.com'));
    const reissue = await screen.findByRole('button', { name: 'Reissue certificate' });
    fireEvent.click(reissue);
    await waitFor(() => expect(toast.success).toHaveBeenCalledWith('A new certificate is on its way for shop.example.com'));
    expect(api.post).toHaveBeenCalledWith('/tenants/t1/domains/d1/certificate/reissue');

    fireEvent.click(screen.getAllByRole('button', { name: 'Check DNS now' })[0]);
    const dns = await screen.findByLabelText('DNS answer');
    expect(within(dns).getByText('Points somewhere else')).toBeInTheDocument();
    expect(within(dns).getByText('a.example.com → b.example.com')).toBeInTheDocument();
    expect(within(dns).getByText('Found, but not the token (y)')).toBeInTheDocument();
  });

  it('shows a failing certificate and a DNS lookup that failed', async () => {
    serve([]);
    api.post.mockResolvedValue({ checkedAt: new Date().toISOString(), error: 'SERVFAIL' } satisfies DnsCheck);
    renderWithQuery(<DomainsSection tenantId="t1" environment={staging} />);

    fireEvent.click(screen.getByRole('button', { name: 'All environments' }));
    fireEvent.click(await screen.findByText('broken.example.com'));
    expect(screen.getByText(/Last attempt failed \(3×\): rate limited/)).toBeInTheDocument();
    expect(screen.getByText('A new certificate has been asked for.')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Check DNS now' }));
    expect(await screen.findByText('DNS did not answer: SERVFAIL')).toBeInTheDocument();
  });

  it('says when an environment has no domains', async () => {
    serve([], []);
    renderWithQuery(<DomainsSection tenantId="t1" environment={staging} />);
    expect(await screen.findByText('No domains in Staging.')).toBeInTheDocument();
  });
});
