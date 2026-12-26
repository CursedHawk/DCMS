import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { api } from '../../lib/api';
import { pick, press, renderPage, type } from '../../test/console';
import { SolutionPage } from './SolutionPage';
import { SolutionsPage } from './SolutionsPage';

vi.mock('@dcms/ui', async (original) => ({ ...(await original<object>()), ...(await import('../../test/nativeSelect')).nativeSelect }));
// Static help text, whose lists need the translations loaded.
vi.mock('./SolutionsGuide', () => ({ SolutionsGuide: () => null }));
vi.mock('../../lib/api', () => ({
  api: { get: vi.fn(), post: vi.fn(), put: vi.fn(), patch: vi.fn(), del: vi.fn(), upload: vi.fn() },
}));

const env = (id: string, name: string, more = {}) => ({
  id, name, order: 0, purpose: 'stage', isProduction: false, laneId: 'p', promotesFrom: [], forkedFrom: null, mergesOwnChangesOnly: false,
  deleteWhenMerged: false, isMember: true, ready: true, setup: null, branch: name, headCommit: 'abcdef1234', branchSources: null,
  autoDeployFrom: null, requiredApprovals: 0, ...more,
});
const DEV = env('d', 'development', { order: -1 });
const PROD = env('p', 'production', { isProduction: true, promotesFrom: ['d'], requiredApprovals: 2 });
const TEST = env('x', 'test', { order: -2 });
const install = (environmentId: string, more = {}) => ({
  environmentId, branch: 'production', headCommit: 'abcdef1234', promotesFrom: ['d'], requiredApprovals: 1, branchSources: null, autoDeployFrom: null,
  version: '1.2.0', managed: true, ...more,
});
const solution = (id: string, more = {}) => ({
  id, uniqueName: id, displayName: id.toUpperCase(), description: null, repository: `acme/${id}`, publisherId: null, isMain: false, installedHere: true,
  installs: [install('p'), install('d', { promotesFrom: [], managed: false })], ...more,
});
const MAIN = solution('main', { displayName: 'Main', isMain: true, installs: [] });
const migration = (n: number) => ({
  migrationId: `m${n}`, name: `Change ${n}`, description: null, origin: 'd', originName: 'development', authorEmail: 'dev@acme.test',
  createdAt: '2026-12-01T10:00:00Z', appliedAt: `2026-12-0${n}T10:00:00Z`, rolledBackAt: null, resolutions: {}, changes: [],
});
const plan = (more = {}) => ({
  manifest: { id: 'k', uniqueName: 'crm', displayName: 'CRM', version: '2.0.0', requires: { plugins: [] } }, solutionId: null, installed: null,
  items: [{ kind: 'roles', key: 'clerk', label: 'Clerk', action: 'add', value: {} }], removed: [], blockers: [], variables: [], linkReferences: [], offers: [], ...more,
});

/** GET answers by path without its query; a function sees the whole path. Anything else is an empty list. */
let answers: Record<string, unknown>;
const jobDone = (result: unknown = null) => ({
  job: { id: 'j', kind: 'x', status: 'Succeeded', titleKey: 'job.title', params: {}, result, stages: [], links: [], origin: { actorKind: 'User', actorName: 'ana@acme.test' }, retryable: false }, stages: [], items: [],
});
const sent = (method: 'post' | 'put' | 'patch' | 'del', path: string) => vi.mocked(api[method]).mock.calls.filter((c) => c[0] === path).map((c) => c[1]);

beforeEach(() => {
  vi.resetAllMocks();
  answers = {
    '/admin/solutions': { preferred: 'hr', solutions: [MAIN, solution('hr'), solution('pay', { installedHere: false, installs: [] })] },
    '/admin/environments/git/convert': { repository: null, cloneUrl: null, previewBranches: null, contentInGit: null },
    '/admin/jobs/j': jobDone(),
    '/admin/jobs': { items: [], nextCursor: null },
  };
  vi.mocked(api.get).mockImplementation((path: string) => Promise.resolve(answers[path.split('?')[0]] ?? []) as never);
  for (const method of ['post', 'put', 'patch', 'del'] as const) vi.mocked(api[method]).mockResolvedValue({ jobId: 'j', id: 'new' } as never);
  vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(new Response(JSON.stringify({
    enabled: true, workspaceId: 'p', environments: [TEST, DEV, PROD], lanes: [{ id: 'p', name: 'Main', color: 'blue', order: 0, isMain: true }],
  })))));
});

const open = (url: string) => renderPage(url, { '/solutions': SolutionsPage, '/solutions/$solutionId': SolutionPage });

describe('the solutions list', () => {
  it('shows each solution and where it is installed, and offers catalogue upgrades', async () => {
    answers['/admin/solutions/catalog'] = [
      { latest: { uniqueName: 'crm', displayName: 'CRM', version: '2.0.0', publisher: 'Acme', notes: 'New reports' }, versions: ['2.0.0', '1.0.0'], installed: '1.0.0' },
      { latest: { uniqueName: 'wiki', displayName: 'Wiki', version: '1.0.0', publisher: null, notes: null }, versions: ['1.0.0'], installed: '1.0.0' },
    ];
    answers['/admin/publishers'] = [];
    open('/solutions');
    expect(await screen.findByRole('link', { name: 'HR' })).toHaveAttribute('href', '/solutions/hr');
    expect(screen.getByRole('link', { name: 'Main' })).toHaveAttribute('href', '/solutions/main');
    expect(screen.getAllByText('1.2.0')).toHaveLength(2);
    expect(await screen.findByText('solutions.catalogue.upToDate')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'solutions.catalogue.upgrade' })).toBeInTheDocument();
  });

  it('makes a solution, naming its repository after it', async () => {
    answers['/admin/publishers'] = [{ id: 'pub', uniqueName: 'acme', displayName: 'Acme', prefix: 'ac' }];
    const router = open('/solutions');
    await press('solutions.new');
    type('deployments.solutions.displayName', '  Lidské zdroje & Mzdy! ');
    expect(screen.getByLabelText('deployments.solutions.uniqueName')).toHaveValue('lidske-zdroje-mzdy');
    type('solutions.descriptionLabel', 'People');
    await pick('deployments.publishers.publisher', /Acme/);
    await press('solutions.create');
    await waitFor(() => expect(sent('post', '/admin/solutions')).toEqual([
      { uniqueName: 'lidske-zdroje-mzdy', displayName: 'Lidské zdroje & Mzdy!', description: 'People', publisherId: 'pub' },
    ]));
    await waitFor(() => expect(router.state.location.pathname).toBe('/solutions/new'));
  });

  it('exports what an environment holds, without what is unticked', async () => {
    answers['/admin/solutions/p/items'] = [{ kind: 'roles', key: 'clerk', label: 'Clerk' }, { kind: 'sites', key: 'shop', label: 'Shop' }];
    open('/solutions');
    await press('solutions.export.start');
    fireEvent.click(await screen.findByRole('checkbox', { name: /Shop/ }));
    type('deployments.solutions.uniqueName', 'crm');
    await press('solutions.export.submit');
    await waitFor(() => expect(sent('post', '/admin/solutions/export-environment')).toEqual([
      expect.objectContaining({ uniqueName: 'crm', environment: 'p', items: ['roles/clerk'], version: '1.0.0' }),
    ]));
  });
});

describe('importing a package', () => {
  const toReview = async () => {
    open('/solutions');
    await press('solutions.import');
    vi.mocked(api.upload).mockResolvedValue({ uploadId: 'u1' } as never);
    fireEvent.change(await screen.findByLabelText('deployments.packages.importTitle'), { target: { files: [new File(['x'], 'crm.zip')] } });
    await screen.findByText('solutions.wizard.source.picked');
    await press('solutions.wizard.next');
    fireEvent.click(await screen.findByRole('radio', { name: /development/ }));
    await press('solutions.wizard.next');
  };
  const planned = (...plans: unknown[]) => {
    const queue = [...plans];
    vi.mocked(api.post).mockImplementation((path: string) =>
      Promise.resolve(path === '/admin/solutions/import/plan' ? (queue.length > 1 ? queue.shift() : queue[0]) : { jobId: 'j' }) as never);
  };

  it('asks for every decision and value before it runs', async () => {
    answers['/admin/jobs/j'] = jobDone({ solutionId: 'crm', name: 'CRM', version: '2.0.0' });
    planned(plan({
      installed: '1.0.0',
      items: [
        { kind: 'roles', key: 'clerk', label: 'Clerk', action: 'update', current: { a: 1 }, value: { a: 2 }, localEdit: true, choices: ['take', 'keep'] },
        { kind: 'sites', key: 'shop', label: 'Shop', action: 'add', value: {} },
      ],
      removed: [{ kind: 'roles', key: 'old', label: 'Old', action: 'remove' }],
      warnings: [{ key: 'some.warning', detail: 'mind this' }],
      variables: [{ name: 'COMPANY', secret: false, description: 'On payslips', default: 'Acme' }, { name: 'KEY', secret: true, description: null, default: null }],
      linkReferences: ['shared'],
    }));
    await toReview();
    expect(await screen.findByText('mind this')).toBeInTheDocument();
    const next = screen.getByRole('button', { name: 'solutions.wizard.next' });
    expect(next).toBeDisabled();
    fireEvent.click(screen.getByRole('radio', { name: /choices.take/ }));
    expect(next).toBeEnabled();
    fireEvent.click(next);

    expect(await screen.findByDisplayValue('Acme')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'solutions.wizard.next' })).toBeDisabled();
    type('deployments.packages.secret', 's3cret');
    await pick('deployments.packages.linkReference', 'production');
    await press('solutions.wizard.next');

    expect(await screen.findByRole('button', { name: 'solutions.wizard.import' })).toBeDisabled();
    fireEvent.click(screen.getByRole('checkbox', { name: /confirmRemovals/ }));
    await press('solutions.wizard.import');
    await waitFor(() => expect(sent('post', '/admin/solutions/import')).toEqual([{
      source: { uploadId: 'u1' }, environment: 'd',
      choices: {
        managed: true, confirmRemovals: true, renames: {}, decisions: { 'roles/clerk': 'take' },
        variables: { COMPANY: 'Acme', KEY: 's3cret' }, linkReferences: { shared: 'p' },
      },
    }]));
    expect(await screen.findByRole('link', { name: 'solutions.wizard.openSolution' })).toHaveAttribute('href', '/solutions/crm');
  });

  it('renames an item another solution owns, and plans again', async () => {
    planned(
      plan({
        manifest: { ...plan().manifest, publisher: { prefix: 'ac' } },
        items: [
          { kind: 'roles', key: 'clerk', label: 'Clerk', action: 'blocked', renamable: true, value: {} },
          { kind: 'sites', key: 'shop', label: 'Shop', action: 'blocked', renamable: false, value: {} },
        ],
        blockers: [{ key: 'environments.errors.ownedByAnother', detail: 'Clerk' }, { key: 'some.blocker', detail: 'no way' }],
      }),
      plan(),
    );
    await toReview();
    expect(await screen.findByText('no way')).toBeInTheDocument();
    expect(screen.getByText('solutions.wizard.review.cannotRename')).toBeInTheDocument();
    expect(screen.getByLabelText('solutions.wizard.review.renameTo')).toHaveValue('ac-clerk');
    await press('solutions.wizard.review.rename');
    await waitFor(() => expect(sent('post', '/admin/solutions/import/plan')).toHaveLength(2));
    expect(sent('post', '/admin/solutions/import/plan')[1]).toMatchObject({ choices: { renames: { 'roles/clerk': 'ac-clerk' } } });
    // Nothing to fill in: straight to the last look.
    await press('solutions.wizard.next');
    expect(await screen.findByText(/solutions.wizard.confirm.renamed/)).toBeInTheDocument();
  });

  it('checks settings that do not fit, and installs a required solution first', async () => {
    const unfit = { kind: 'plugins', key: 'mail', label: 'Mail', action: 'add', value: {}, settings: [{ pointer: '/smtp/host', message: 'required' }] };
    const needs = plan({ items: [unfit], blockers: [{ key: 'environments.errors.solutionRequired', detail: 'base' }], offers: [{ uniqueName: 'base', version: '1.0.0' }] });
    planned(needs, plan(), plan({ items: [unfit] }), plan());
    await toReview();
    await press('solutions.wizard.review.installFirst');
    await waitFor(() => expect(sent('post', '/admin/solutions/import')).toEqual([
      expect.objectContaining({ source: { catalogName: 'base', catalogVersion: '1.0.0' }, environment: 'd' }),
    ]));
    await waitFor(() => expect(sent('post', '/admin/solutions/import/plan')).toHaveLength(3));
    fireEvent.change(await within(await screen.findByText('smtp › host').then((e) => e.closest('label')!)).findByRole('textbox'), { target: { value: 'mail.acme.test' } });
    await press('solutions.wizard.review.checkSettings');
    await waitFor(() => expect(sent('post', '/admin/solutions/import/plan')[3]).toMatchObject({ choices: { settings: { 'plugins/mail': { '/smtp/host': 'mail.acme.test' } } } }));
  });

  it('starts from a catalogue version, into a new empty environment', async () => {
    answers['/admin/solutions/catalog'] = [{ latest: { uniqueName: 'crm', displayName: 'CRM', version: '2.0.0', publisher: null, notes: null }, versions: ['2.0.0', '1.0.0'], installed: null }];
    planned(plan({ blockers: [{ key: 'environments.errors.importGated', detail: null }] }));
    open('/solutions');
    await press('solutions.import');
    await screen.findByText('solutions.wizard.source.catalogue');
    await pick('solutions.wizard.source.solution', 'CRM');
    await pick('solutions.versions.number', '1.0.0');
    await press('solutions.wizard.source.use');
    await press('solutions.wizard.next');
    await press('solutions.wizard.next');
    expect(await screen.findByText('solutions.wizard.review.gatedTitle')).toBeInTheDocument();
    await press('solutions.wizard.review.otherEnvironment');
    vi.mocked(api.post).mockResolvedValue(env('n', 'trial') as never);
    type('solutions.wizard.target.new', 'trial');
    await press('solutions.wizard.target.create');
    expect(await screen.findByRole('radio', { name: /trial/ })).toBeChecked();
    expect(sent('post', '/admin/environments')).toEqual([{ name: 'trial', empty: true }]);
  });
});

describe('one solution', () => {
  it('says what needs someone, and leads there', async () => {
    answers['/admin/environments/changes'] = [{ id: 'roles/clerk', kind: 'roles', key: 'clerk', label: 'Clerk', op: 'add', before: null, after: {}, outcome: null }];
    answers['/admin/environments/pending'] = [{ migration: migration(3), changes: [] }];
    answers['/admin/environments/deploy-requests'] = [{ number: 7, title: 'Deploy', url: null, from: 'feature/x', head: 'b', approvals: 1, required: 2 }];
    answers['/admin/environments/migrations'] = [migration(2), migration(1)];
    answers['/admin/solutions/hr/versions'] = [
      { version: '1.1.0', createdAt: '2026-11-01T00:00:00Z', installedIn: ['p'] }, { version: '1.2.0', createdAt: '2026-12-01T00:00:00Z', installedIn: [] },
    ];
    const router = open('/solutions/hr');
    expect(await screen.findByRole('heading', { name: /HR/, level: 1 })).toBeInTheDocument();
    expect(screen.getByText('acme/hr')).toBeInTheDocument();
    expect(await screen.findByText('solutions.overview.requests')).toBeInTheDocument();
    expect(await screen.findByText('solutions.overview.waiting')).toBeInTheDocument();
    expect(await screen.findByText('Change 2')).toBeInTheDocument();
    fireEvent.click(await screen.findByText('solutions.overview.uncommitted'));
    await waitFor(() => expect(router.state.location.search).toEqual({ tab: 'changes' }));
    expect(await screen.findByText('Clerk')).toBeInTheDocument();
  });

  it.each(['history', 'versions', 'branches', 'pipeline', 'items'])('opens %s from its address', async (tab) => {
    answers['/admin/environments/migrations'] = [migration(1)];
    answers['/admin/solutions/hr/items'] = [{ kind: 'roles', key: 'clerk', label: 'Clerk' }];
    open(`/solutions/hr?tab=${tab}`);
    expect(await screen.findByRole('tab', { name: new RegExp(`tabs.${tab}`), selected: true })).toBeInTheDocument();
    expect(screen.getByRole('tabpanel')).not.toBeEmptyDOMElement();
  });

  it('deploys from what feeds it, or from a branch or version someone picks', async () => {
    answers['/admin/environments/branches'] = [{ name: 'feature/x', head: 'b'.repeat(40), environment: null, check: 'success', deploysHere: true, autoDeploys: false }];
    answers['/admin/solutions/hr/versions'] = [{ version: '1.3.0', createdAt: '2026-12-01T00:00:00Z', installedIn: [] }];
    open('/solutions/hr?tab=deploy');
    await screen.findByText('solutions.deploy.otherTitle');
    await pick('solutions.deploy.pick', 'solutions.deploy.version');
    await waitFor(() => expect(vi.mocked(api.get).mock.calls.some(([p]) => p.startsWith('/admin/environments/pending?') && p.includes('1.3.0'))).toBe(true));
  });

  it('is installed where it is not yet', async () => {
    open('/solutions/pay');
    await press('solutions.settings.install');
    await waitFor(() => expect(sent('post', '/admin/solutions/pay/install')).toEqual([{ environment: 'p' }]));
  });

  it('says so when there is no such solution', async () => {
    open('/solutions/nope');
    expect(await screen.findByText('solutions.notFound')).toBeInTheDocument();
  });
});

describe("a solution's settings", () => {
  it('saves its names and what its variables mean', async () => {
    answers['/admin/solutions/hr/variables'] = [
      { name: 'HOST', secret: false, used: true, description: null, default: null }, { name: 'KEY', secret: true, used: false, description: null, default: null },
    ];
    open('/solutions/hr?tab=settings');
    fireEvent.change(await screen.findByLabelText('deployments.solutions.displayName'), { target: { value: 'People' } });
    fireEvent.click(screen.getAllByRole('button', { name: 'actions.save' })[0]);
    await waitFor(() => expect(sent('patch', '/admin/solutions/hr')).toEqual([{ displayName: 'People', description: '' }]));
    fireEvent.change(await screen.findByLabelText('solutions.settings.variableDefault'), { target: { value: 'acme.test' } });
    fireEvent.click(screen.getAllByRole('button', { name: 'actions.save' })[1]);
    await waitFor(() => expect(sent('patch', '/admin/solutions/hr')[1]).toEqual({
      variables: { HOST: { description: null, default: 'acme.test' }, KEY: { description: null, default: null } },
    }));
  });

  it('is uninstalled only after its review, and not at all when something needs it', async () => {
    open('/solutions/hr?tab=settings');
    answers['/admin/solutions/hr/uninstall'] = { removed: [{ kind: 'roles', key: 'clerk', label: 'Clerk', action: 'remove' }], blockers: [{ key: 'x', detail: 'CRM' }] };
    const uninstall = await screen.findAllByRole('button', { name: 'deployments.packages.uninstall' });
    fireEvent.click(uninstall[0]);
    await waitFor(() => expect(vi.mocked(api.get).mock.calls.some(([p]) => p.startsWith('/admin/solutions/hr/uninstall'))).toBe(true));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();

    answers['/admin/solutions/hr/uninstall'] = { removed: [], blockers: [] };
    fireEvent.click(uninstall[0]);
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'deployments.packages.uninstall' }));
    await waitFor(() => expect(sent('post', '/admin/solutions/hr/uninstall')).toEqual([{ environment: expect.any(String), confirmRemovals: true }]));
  });

  it('is deleted once it is installed nowhere, and takes new items when asked', async () => {
    answers['/admin/solutions'] = { preferred: null, solutions: [MAIN, solution('pay', { installs: [] })] };
    const router = open('/solutions/pay?tab=settings');
    await press('deployments.solutions.makePreferred');
    await waitFor(() => expect(sent('put', '/admin/solutions/preferred')).toEqual([{ solution: 'pay' }]));
    await press('solutions.settings.delete');
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'actions.delete' }));
    await waitFor(() => expect(sent('del', '/admin/solutions/pay')).toHaveLength(1));
    await waitFor(() => expect(router.state.location.pathname).toBe('/solutions'));
  });
});

describe("a solution's changes, as they travel", () => {
  const change = (key: string, more = {}) => ({ id: `roles/${key}`, kind: 'roles', key, label: key, op: 'update', before: { a: 1, b: 'x' }, after: { a: 2, b: 'x' }, outcome: null, ...more });

  it('commits what is ticked: configuration by default, content only when chosen', async () => {
    answers['/admin/environments/changes'] = [
      change('clerk'), change('boss', { op: 'add', before: null, after: { list: [1, 2], nested: { x: 1 }, none: null, text: 'y'.repeat(90) } }),
      change('page', { id: 'content/page', kind: 'content', before: 'old', after: 'new' }),
    ];
    answers['/admin/environments/code-status'] = [{ kind: 'sites', key: 'shop', label: 'Shop', drafts: ['work'], unbuilt: true }];
    open('/solutions/hr?tab=changes');
    fireEvent.click(await screen.findByRole('checkbox', { name: 'deployments.include', checked: false }));
    fireEvent.click(screen.getAllByRole('checkbox', { name: 'deployments.include' })[0]);
    fireEvent.change(document.getElementById('migration-name')!, { target: { value: ' New roles ' } });
    fireEvent.submit(document.getElementById('migration-name')!.closest('form')!);
    // Someone's code is not committed: said first, and the commit goes on only when they say so.
    expect(sent('post', '/admin/environments/migrations')).toEqual([]);
    await press('deployments.codeLeft.goOn');
    await waitFor(() => expect(sent('post', '/admin/environments/migrations')).toEqual([
      { name: 'New roles', description: undefined, changes: ['roles/boss', 'content/page'], solution: 'hr' },
    ]));
  });

  it('deploys only once every conflict is decided', async () => {
    answers['/admin/environments/pending'] = [
      { migration: migration(1), changes: [change('clerk', { outcome: 'conflict', current: { a: 3 }, conflicts: [{ path: '/a', ours: 3, theirs: 2 }] })] },
      { migration: migration(2), changes: [
        change('boss', { outcome: 'apply', notice: 'Two people hold it.' }),
        change('page', { outcome: 'merge', current: {}, merged: { a: 2 } }),
      ] },
    ];
    open('/solutions/hr?tab=deploy');
    const all = await screen.findByRole('button', { name: 'deployments.deployAll' });
    expect(all).toBeDisabled();
    fireEvent.click(screen.getByRole('radio', { name: /theirs/ }));
    expect(screen.getByRole('button', { name: 'deployments.deploy' })).toBeEnabled();
    expect(all).toBeDisabled();
    fireEvent.click(screen.getByRole('radio', { name: /clear-links/ }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'deployments.skipHere' }));
    expect(all).toBeEnabled();
    fireEvent.click(all);
    await waitFor(() => expect(sent('post', '/admin/environments/pending/apply')).toEqual([expect.objectContaining({
      upTo: 'm2', solution: 'hr', resolutions: { 'm1/roles/clerk#/a': 'theirs', 'm2/roles/boss': 'clear-links', 'm2/roles/page': 'skip' },
    })]));
  });

  it('rolls the last deployment back, and shows what a commit changed', async () => {
    answers['/admin/environments/migrations'] = [{ ...migration(2), commit: 'c'.repeat(40), changes: [change('clerk')] }, { ...migration(1), rolledBackAt: '2026-12-03T00:00:00Z' }];
    answers['/admin/environments/migrations/m2/rollback'] = { migration: migration(2), changes: [change('clerk', { outcome: 'conflict', current: {} })] };
    answers[`/admin/solutions/hr/commits/${'c'.repeat(40)}`] = [];
    open('/solutions/hr?tab=history');
    await press('solutions.history.openCommit');
    expect(await screen.findByText('solutions.history.empty')).toBeInTheDocument();
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });
    await press('deployments.rollBack');
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(await within(dialog).findByRole('radio', { name: /overwrite/ }));
    fireEvent.click(within(dialog).getByRole('button', { name: 'deployments.rollBack' }));
    await waitFor(() => expect(sent('post', '/admin/environments/migrations/m2/rollback')).toEqual([{ resolutions: { 'm2/roles/clerk': 'overwrite' }, solution: 'hr' }]));
  });

  it('takes back what was committed here', async () => {
    answers['/admin/environments/migrations'] = [{ ...migration(2), cutHere: true }];
    open('/solutions/hr?tab=history');
    await press('deployments.withdraw');
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'deployments.withdraw' }));
    await waitFor(() => expect(sent('post', '/admin/environments/migrations/m2/withdraw?solution=hr')).toHaveLength(1));
  });

  it('makes a version higher than the last, compares two and deploys one', async () => {
    const version = (v: string, installedIn: string[]) => ({
      version: v, commit: 'd'.repeat(40), notes: `Notes ${v}`, source: 'made', madeIn: 'd', package: true, size: 2048, sha256: null, createdBy: 'ana@acme.test',
      createdAt: '2026-12-01T00:00:00Z', installedIn,
    });
    answers['/admin/solutions/hr/versions'] = [version('1.2.0', ['p']), version('1.10.0', [])];
    answers['/admin/solutions/hr/compare'] = [change('clerk')];
    open('/solutions/hr?tab=versions');
    expect((await screen.findAllByRole('heading', { level: 3 })).map((h) => h.textContent)).toEqual(['v1.10.0', 'v1.2.0']);
    await press('solutions.versions.compare');
    expect(await within(await screen.findByRole('dialog')).findByText('clerk')).toBeInTheDocument();
    fireEvent.keyDown(screen.getByRole('dialog'), { key: 'Escape' });
    await press('solutions.versions.deployHere');
    expect(await screen.findByText('deployments.upToDate')).toBeInTheDocument();

    await press('solutions.versions.create');
    const dialog = within(await screen.findByRole('dialog'));
    const number = dialog.getByRole('textbox', { name: 'solutions.versions.number' });
    expect(number).toHaveValue('1.11.0');
    fireEvent.change(number, { target: { value: '1.3.0' } });
    expect(dialog.getByText('solutions.versions.mustBeHigher')).toBeInTheDocument();
    fireEvent.click(dialog.getByRole('button', { name: /bump.major/ }));
    fireEvent.click(dialog.getByRole('button', { name: 'solutions.versions.create' }));
    await waitFor(() => expect(sent('post', '/admin/solutions/hr/versions')).toEqual([{ version: '2.0.0', notes: undefined, environment: 'p' }]));
  });

  it('moves the items someone picks into another solution', async () => {
    answers['/admin/solutions/hr/items'] = [{ id: 'roles/clerk', kind: 'roles', key: 'clerk', label: 'Clerk' }, { id: 'sites/shop', kind: 'sites', key: 'shop', label: 'Shop' }];
    open('/solutions/hr?tab=items');
    await screen.findAllByText('Clerk');
    await pick('solutions.items.kind', 'sites');
    expect(screen.queryByText('Clerk')).not.toBeInTheDocument();
    fireEvent.click(screen.getAllByRole('checkbox')[0]);
    await pick('solutions.items.moveTo', 'Main');
    await press('solutions.items.move');
    await waitFor(() => expect(sent('post', '/admin/solutions/main/items')).toEqual([{ items: ['sites/shop'] }]));
  });

  it('saves where each stage takes deployments from', async () => {
    open('/solutions/hr?tab=pipeline');
    fireEvent.change(await screen.findByLabelText('environments.git.previewBranches'), { target: { value: 'try/*' } });
    await press('common.save');
    await waitFor(() => expect(sent('patch', '/admin/solutions/hr')).toEqual([{ previewBranches: 'try/*' }]));
    const last = <T,>(list: T[]) => list[list.length - 1];
    fireEvent.click(screen.getByRole('checkbox', { checked: true }));
    fireEvent.change(last(screen.getAllByLabelText('environments.git.branchSources')), { target: { value: 'release/*' } });
    fireEvent.submit(last(screen.getAllByLabelText('environments.git.branchSources')).closest('form')!);
    await waitFor(() => expect(sent('patch', '/admin/solutions/hr/pipeline')).toEqual([
      { promotesFrom: [], branchSources: 'release/*', autoDeployFrom: '', requiredApprovals: 1 },
    ]));
  });
});
