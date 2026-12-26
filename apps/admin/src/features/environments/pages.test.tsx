import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { api } from '../../lib/api';
import { pick, press, renderPage, type } from '../../test/console';
import { EnvironmentsPage } from './EnvironmentsPage';
import { laneRepoName } from './api';
import { VariablesPanel } from './VariablesPanel';

vi.mock('@dcms/ui', async (original) => ({ ...(await original<object>()), ...(await import('../../test/nativeSelect')).nativeSelect }));
vi.mock('../../lib/api', () => ({
  api: { get: vi.fn(), post: vi.fn(), put: vi.fn(), patch: vi.fn(), del: vi.fn(), upload: vi.fn() },
}));

let answers: Record<string, unknown>;
const sent = (method: 'post' | 'put' | 'patch' | 'del', path: string) => vi.mocked(api[method]).mock.calls.filter((c) => c[0] === path).map((c) => c[1]);

beforeEach(() => {
  vi.resetAllMocks();
  answers = {};
  vi.mocked(api.get).mockImplementation((path: string) => Promise.resolve(answers[path.split('?')[0]] ?? []) as never);
  for (const method of ['post', 'put', 'patch', 'del'] as const) vi.mocked(api[method]).mockResolvedValue({} as never);
});

it.each([['Main line', 'main-line'], ['--Účetní  2026--', 'ucetni-2026'], ['!!!', 'lane'], [`${'a'.repeat(59)} b`, 'a'.repeat(59)]])(
  'names the repository of %s', (name, repo) => expect(laneRepoName(name)).toBe(repo));

describe("an environment's variables", () => {
  const show = () => renderPage('/', { '/': () => <VariablesPanel environmentId="p" /> });

  it('sets one, removes an unused one, and frees a setting', async () => {
    answers['/admin/environments/p/variables'] = {
      variables: [{ name: 'API_HOST', secret: false, value: 'acme.test' }, { name: 'OLD', secret: true, value: null }],
      uses: [{ kind: 'plugins', key: 'mail', path: '/host', expression: '${{ vars.API_HOST }}' }],
    };
    show();
    expect(await screen.findByText('acme.test')).toBeInTheDocument();
    const [used, unused] = screen.getAllByRole('button', { name: 'environments.variables.remove' });
    expect(used).toBeDisabled();
    fireEvent.click(unused);
    await waitFor(() => expect(sent('del', '/admin/environments/p/variables/OLD')).toHaveLength(1));

    type('environments.variables.name', ' TOKEN ');
    type('environments.variables.value', 'abc');
    fireEvent.click(screen.getByRole('checkbox'));
    expect(screen.getByLabelText('environments.variables.value')).toHaveAttribute('type', 'password');
    await press('environments.variables.set');
    await waitFor(() => expect(sent('put', '/admin/environments/p/variables/TOKEN')).toEqual([{ value: 'abc', secret: true }]));

    await press('environments.variables.unbind');
    await waitFor(() => expect(vi.mocked(api.del).mock.calls.at(-1)![0]).toContain('/bindings?kind=plugins&key=mail'));
  });

  it("makes a setting, or an app's secret, come from one", async () => {
    answers['/admin/environments/p/variables'] = { variables: [{ name: 'TOKEN', secret: true, value: null }], uses: [] };
    answers['/admin/environments/p/items'] = [{ kind: 'plugins', key: 'mail', label: 'Mail', value: { host: 'x', port: 25 } }];
    show();
    await press('environments.variables.bind');
    await pick('environments.variables.item', /Mail/);
    await pick('environments.variables.setting', '/host');
    type('environments.variables.expression', '${{ vars.API_HOST }}');
    await press('environments.variables.bindSubmit');
    await waitFor(() => expect(sent('post', '/admin/environments/p/bindings')).toEqual([{ kind: 'plugins', key: 'mail', path: '/host', expression: '${{ vars.API_HOST }}' }]));

    await pick('environments.variables.setting', 'environments.variables.aSecret');
    type('environments.variables.secretName', 'password');
    await pick('environments.variables.expression', 'TOKEN');
    await press('environments.variables.bindSubmit');
    await waitFor(() => expect(sent('post', '/admin/environments/p/bindings')[1]).toEqual(
      { kind: 'plugins', key: 'mail', path: '$secrets/password', expression: '${{ secrets.TOKEN }}' }));
  });
});

describe('the environments page', () => {
  const env = (id: string, name: string, more = {}) => ({
    id, name, order: 0, purpose: 'stage', isProduction: false, laneId: 'p', promotesFrom: [], forkedFrom: null, mergesOwnChangesOnly: false,
    deleteWhenMerged: false, isMember: true, ready: true, setup: null, ...more,
  });
  const PROD = env('p', 'production', { isProduction: true, promotesFrom: ['d'] });
  const MAIN = { id: 'p', name: 'Main', color: 'blue', order: 0, isMain: true };
  const show = (url: string, data: object) => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(new Response(JSON.stringify({ enabled: true, workspaceId: 'p', lanes: [MAIN], ...data })))));
    answers['/admin/jobs'] = { items: [], nextCursor: null };
    return renderPage(url, { '/environments': EnvironmentsPage, '/settings/environments': EnvironmentsPage });
  };
  const all = [env('d', 'development', { order: -1 }), PROD, env('f', 'try-it', { purpose: 'feature', forkedFrom: 'd' })];

  it('shows each lane with its stages, and adds a lane', async () => {
    show('/environments', { environments: all });
    const lane = await screen.findByRole('list', { name: 'lanes.lane' });
    for (const name of ['development', 'production', 'try-it']) expect(within(lane).getAllByText(name).length).toBeGreaterThan(0);
    vi.mocked(api.post).mockResolvedValue({ ...MAIN, id: 'l2', name: 'Shop', isMain: false } as never);
    await press('lanes.newTitle');
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getAllByRole('textbox')[0], { target: { value: 'Shop' } });
    await press('lanes.create');
    await waitFor(() => expect(sent('post', '/admin/environments/lanes')).toEqual([expect.objectContaining({ name: 'Shop' })]));
  });

  it('opens one environment from its address', async () => {
    show('/environments?env=development', { environments: all });
    expect(await screen.findByRole('heading', { name: /development/, level: 1 })).toBeInTheDocument();
    expect(screen.getByRole('tab', { selected: true })).toBeInTheDocument();
  });

  it('names the service line when environments are switched on', async () => {
    show('/settings/environments', { enabled: false, environments: [PROD] });
    await press('environments.enable.start');
    const name = within(await screen.findByRole('dialog')).getByRole('textbox');
    fireEvent.change(name, { target: { value: 'Main line' } });
    await press('environments.enable.next');
    await waitFor(() => expect(sent('post', '/admin/environments/enable')).toEqual([{ name: 'Main line' }]));
  });
});
