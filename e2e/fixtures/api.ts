import type { Page, Route, Request } from '@playwright/test';
import * as data from './data';
import { OPERATOR_SUB } from './oidc';

export interface RecordedRequest {
  method: string;
  /** Path only, no query. `/api/admin/media`. */
  path: string;
  query: URLSearchParams;
  headers: Record<string, string>;
  /** Parsed JSON body when the request sent one, otherwise the raw string or null. */
  body: unknown;
}

type Responder = (ctx: {
  route: Route;
  request: Request;
  params: Record<string, string>;
  query: URLSearchParams;
  body: unknown;
}) => unknown | Promise<unknown>;

interface Entry {
  method: string;
  segments: string[];
  respond: Responder;
}

/** A 1x1 transparent PNG, for the routes that answer with bytes rather than JSON. */
const PNG = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==',
  'base64',
);

/**
 * The server, as far as the browser is concerned.
 *
 * <p>Installed with `page.route`, so it intercepts inside the browser: the Vite dev server's
 * proxy is never reached and no backend needs to exist. Three things it does that a plain
 * `page.route` call does not:</p>
 *
 * <ul>
 *   <li><b>Records every request</b>, so a spec can assert on what the console sent — the
 *   `X-Dcms-Tenant` header after a workspace switch, the body of a move, the fact that a
 *   forbidden screen never issued its query at all.</li>
 *   <li><b>Fails loudly on an unmocked path.</b> An unknown route answers 501 and lands in
 *   `missing`, and `expectNoMissingRoutes()` turns that into a test failure. Silently answering
 *   404 would make a fixture gap look like an application bug, which is the failure mode that
 *   makes mocked E2E worthless.</li>
 *   <li><b>Lets one spec override one route</b> without restating the dataset.</li>
 * </ul>
 */
export class MockApi {
  readonly requests: RecordedRequest[] = [];
  readonly missing: string[] = [];
  private readonly entries: Entry[] = [];

  /**
   * Registers a handler. `pattern` may contain `:name` segments and a trailing `*`.
   * Later registrations win, so a spec's override beats the default set.
   */
  on(method: string, pattern: string, respond: Responder | unknown): this {
    this.entries.unshift({
      method: method.toUpperCase(),
      segments: pattern.split('/').filter(Boolean),
      respond: typeof respond === 'function' ? (respond as Responder) : () => respond,
    });
    return this;
  }

  /** Every request the console made to `path` (exact, query ignored). */
  requestsTo(method: string, path: string): RecordedRequest[] {
    return this.requests.filter((r) => r.method === method.toUpperCase() && r.path === path);
  }

  expectNoMissingRoutes(): void {
    if (this.missing.length > 0) {
      throw new Error(
        `The console called routes with no fixture:\n  ${this.missing.join('\n  ')}\n` +
          'Add them in e2e/fixtures/api.ts, or override them in the spec.',
      );
    }
  }

  async install(page: Page): Promise<void> {
    await page.route('**/api/**', async (route, request) => {
      const url = new URL(request.url());
      const method = request.method();
      const body = parseBody(request);

      this.requests.push({
        method,
        path: url.pathname,
        query: url.searchParams,
        headers: request.headers(),
        body,
      });

      // A preflight never carries an app-level answer; letting it fall through to the 501
      // below would make every cross-origin fixture look broken.
      if (method === 'OPTIONS') return route.fulfill({ status: 204, body: '' });

      const segments = url.pathname.split('/').filter(Boolean);
      const hit = best(this.entries, method, segments);
      if (hit) {
        const result = await hit.entry.respond({
          route,
          request,
          params: hit.params,
          query: url.searchParams,
          body,
        });
        // A responder that returns nothing has fulfilled the route itself — that is how the
        // byte-serving and status-code cases are written.
        if (result === undefined) return;
        return route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify(result),
        });
      }

      this.missing.push(`${method} ${url.pathname}`);
      await route.fulfill({
        status: 501,
        contentType: 'application/json',
        body: JSON.stringify({ error: 'e2e: no fixture for this route', method, path: url.pathname }),
      });
    });
  }
}

/**
 * The matching entry, preferring the one with the most literal segments.
 *
 * <p>Registration order alone is not enough: `/media/:id` and `/media/folders` both match
 * `GET /api/admin/media/folders`, and whichever happened to be registered later would win —
 * which is how a fixture set starts answering the folder list with an asset. Literal segments
 * beat parameters; among equally specific patterns the most recently registered wins, so a
 * spec's override of the exact same path still takes precedence.</p>
 */
function best(
  entries: Entry[],
  method: string,
  segments: string[],
): { entry: Entry; params: Record<string, string> } | null {
  let winner: { entry: Entry; params: Record<string, string>; score: number } | null = null;
  for (const entry of entries) {
    if (entry.method !== method) continue;
    const params = match(entry.segments, segments);
    if (!params) continue;
    const score = entry.segments.filter((s) => !s.startsWith(':') && s !== '*').length;
    if (!winner || score > winner.score) winner = { entry, params, score };
  }
  return winner ? { entry: winner.entry, params: winner.params } : null;
}

function match(pattern: string[], actual: string[]): Record<string, string> | null {
  const params: Record<string, string> = {};
  for (let i = 0; i < pattern.length; i++) {
    const p = pattern[i];
    if (p === '*') return params;
    if (i >= actual.length) return null;
    if (p.startsWith(':')) {
      params[p.slice(1)] = actual[i];
      continue;
    }
    if (p !== actual[i]) return null;
  }
  return pattern.length === actual.length ? params : null;
}

function parseBody(request: Request): unknown {
  const raw = request.postData();
  if (raw == null) return null;
  try {
    return JSON.parse(raw);
  } catch {
    return raw;
  }
}

/** The admin SPA's default world: one workspace, an operator who may do everything in it. */
export function adminApi(
  options: { permissions?: string[]; isSuperAdmin?: boolean; tenants?: typeof data.PLATFORM_TENANTS } = {},
): MockApi {
  const api = new MockApi();
  const me = {
    isSuperAdmin: options.isSuperAdmin ?? false,
    permissions: options.permissions ?? data.ALL_TENANT_PERMISSIONS,
  };

  // Registration order does not matter for correctness (later wins, and none of these overlap),
  // but it reads as the shell first and then one block per feature.
  api
    .on('GET', '/api/admin/me/permissions', me)
    .on('GET', '/api/admin/platform/notice', null)
    .on('GET', '/api/admin/me/tenants', [data.TENANT, data.OTHER_TENANT])
    .on('GET', '/api/admin/navigation', data.NAVIGATION)
    .on('GET', '/api/admin/plugin-ui', data.PLUGIN_UI)
    .on('GET', '/api/admin/forms', data.FORMS_INSTANCES)
    .on('GET', '/api/admin/forms/:id/submissions', data.FORM_SUBMISSIONS)
    .on('GET', '/api/admin/notifications', data.NOTIFICATIONS)
    .on('POST', '/api/admin/notifications/read-all', { updated: 1 })
    .on('POST', '/api/admin/notifications/:id/read', {})
    .on('POST', '/api/admin/notifications/:id/dismiss', {})
    // The jobs ring beside the bell asks for active and recently finished jobs on every page.
    .on('GET', '/api/admin/jobs', { items: [], nextCursor: null })
    // A job a page follows (ADR 0045 part 2: commits, versions, imports): done at once, with what a test put in its id.
    .on('GET', '/api/admin/jobs/:id', ({ params }) => ({ job: data.finishedJob(params.id), children: [] }))

    .on('GET', '/api/admin/media', ({ query }) => {
      const folderId = query.get('folderId');
      if (folderId == null) return data.MEDIA_ASSETS;
      if (folderId === '00000000-0000-0000-0000-000000000000') {
        return data.MEDIA_ASSETS.filter((a) => a.folderId == null);
      }
      return data.MEDIA_ASSETS.filter((a) => a.folderId === folderId);
    })
    .on('GET', '/api/admin/media/page', ({ query }) => {
      const folderId = query.get('folderId');
      const search = (query.get('search') ?? '').toLowerCase();
      const items = data.MEDIA_ASSETS.filter(
        (a) =>
          (!folderId || a.folderId === (folderId === '00000000-0000-0000-0000-000000000000' ? null : folderId)) &&
          (!query.get('category') || a.category === query.get('category')) &&
          a.fileName.includes(search),
      );
      return { items, nextCursor: null, total: items.length };
    })
    .on('GET', '/api/admin/media/folders', data.MEDIA_FOLDERS)
    .on('GET', '/api/admin/media/usage', data.MEDIA_USAGE)
    .on('GET', '/api/admin/usage', data.USAGE)
    .on('POST', '/api/admin/usage/recalculate', { ...data.USAGE, measuredAt: new Date().toISOString() })
    .on('GET', '/api/admin/environments', data.ENVIRONMENTS_OFF)
    .on('GET', '/api/admin/environments/changes', [])
    .on('GET', '/api/admin/environments/copy-scopes', [
      { scope: 'dynamic-apps-records', personalData: false },
      { scope: 'form-submissions', personalData: true },
    ])
    .on('GET', '/api/admin/environments/migrations', [])
    .on('GET', '/api/admin/environments/branches', [])
    .on('GET', '/api/admin/environments/pending', [])
    .on('GET', '/api/admin/environments/code-status', [])
    .on('GET', '/api/admin/environments/deploy-requests', [])
    .on('GET', '/api/admin/publishers', [])
    .on('GET', '/api/admin/solutions/catalog', [])
    .on('GET', '/api/admin/solutions/owners', { preferred: null, items: [] })
    .on('POST', '/api/admin/environments/lanes', ({ body }) => ({ id: 'lane-new', order: 9, isMain: false, color: 'lagoon', ...(body as object) }))
    .on('PATCH', '/api/admin/environments/lanes/:id', ({ params, body }) => ({ id: params.id, ...(body as object) }))
    .on('DELETE', '/api/admin/environments/lanes/:id', null)
    .on('GET', '/api/admin/solutions', {
      preferred: null,
      solutions: [{ id: 'main', uniqueName: 'main', displayName: 'Main', description: null, repository: null, isMain: true, installedHere: true, installs: [] }],
    })
    .on('GET', '/api/admin/solutions/:id/items', [])
    .on('GET', '/api/admin/solutions/:id/versions', [])
    .on('GET', '/api/admin/solutions/:id/compare', [])
    .on('GET', '/api/admin/solutions/:id/variables', [])
    .on('GET', '/api/admin/solutions/:id/commits/:sha', [])
    .on('PATCH', '/api/admin/solutions/:id', { id: 'main' })
    .on('DELETE', '/api/admin/solutions/:id', { jobId: 'j-delete' })
    .on('POST', '/api/admin/solutions/uploads', { uploadId: 'u1', size: 2, expiresAt: '2026-12-11T00:00:00Z' })
    .on('GET', '/api/admin/environments/:id/policies', [])
    .on('PUT', '/api/admin/environments/:id/policies', {})
    .on('GET', '/api/admin/environments/:id/links', [])
    .on('GET', '/api/admin/environments/:id/link-references', {})
    .on('GET', '/api/admin/environments/:id/offers', [])
    .on('GET', '/api/admin/media/:id', ({ params }) => {
      const asset = data.MEDIA_ASSETS.find((a) => a.id === params.id);
      return { ...asset, contentType: 'image/png', originalDeletedAt: null, variants: [] };
    })
    .on('GET', '/api/admin/media/:id/content', async ({ route }) => {
      await route.fulfill({ status: 200, contentType: 'image/png', body: PNG });
      return undefined;
    })
    // Drive is unconfigured unless a spec says otherwise, as on a platform without a Google app.
    .on('GET', '/api/admin/media/google-drive/config', async ({ route }) => {
      await route.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
      return undefined;
    })
    .on('POST', '/api/admin/media/move', { moved: 1 })
    .on('POST', '/api/admin/media/delete', { deleted: 1 })
    .on('POST', '/api/admin/media/delete-originals', { deleted: 1, skipped: 0, freedBytes: 20_480 })
    .on('POST', '/api/admin/media/folders', ({ body }) => ({
      id: 'bbbbbbbb-0000-0000-0000-00000000000f',
      name: (body as { name: string }).name,
      parentId: (body as { parentId?: string | null }).parentId ?? null,
      createdAt: new Date().toISOString(),
      assetCount: 0,
    }))
    .on('PATCH', '/api/admin/media/folders/:id', {})
    .on('POST', '/api/admin/media/folders/:id/move', {})
    .on('DELETE', '/api/admin/media/folders/:id', {})

    .on('GET', '/api/admin/plugins/instances', data.PLUGIN_INSTANCES)
    // External API connections (Settings › Connections); the visual builder lists their operations.
    .on('GET', '/api/admin/connections', [])
    .on('GET', '/api/admin/plugins/catalog', data.PLUGIN_CATALOG)
    // The assistant's plugin contract tools (plane=ai): none unless a spec says otherwise.
    .on('GET', '/api/admin/contracts', [])
    .on('GET', '/api/admin/marketplace', data.MARKETPLACE)
    .on('GET', '/api/admin/marketplace/:id/reference', data.PLUGIN_REFERENCE)
    // A plugin instance's data sets (docs/adr/0018).
    .on('GET', '/api/admin/plugins/:slug/_data', data.PLUGIN_DATA_SETS)
    .on('GET', '/api/admin/plugins/:slug/_data/:set', ({ query }) => {
      const search = (query.get('search') ?? '').toLowerCase();
      const rows = data.PLUGIN_DATA_ROWS.filter((r) => !search || r.values.email.includes(search));
      return { rows, total: rows.length, page: 1, pageSize: 25 };
    })
    .on('GET', '/api/admin/plugins/:slug/_data/:set/row', ({ query }) =>
      data.PLUGIN_DATA_ROWS.find((r) => r.key === query.get('key')),
    )
    .on('PUT', '/api/admin/plugins/:slug/_data/:set/row', ({ query, body }) => ({
      ...data.PLUGIN_DATA_ROWS.find((r) => r.key === query.get('key')),
      values: { ...data.PLUGIN_DATA_ROWS.find((r) => r.key === query.get('key'))?.values, ...(body as object) },
    }))
    .on('POST', '/api/admin/plugins/:slug/_data/:set/actions/:action', ({ body }) => ({
      affected: (body as { keys: string[] }).keys.length,
      message: null,
    }))
    .on('POST', '/api/admin/plugins/instances', ({ body }) => ({
      id: 'cccccccc-0000-0000-0000-00000000000f',
      pluginId: (body as { pluginId: string }).pluginId,
      slug: (body as { slug?: string }).slug ?? 'new-instance',
      name: (body as { name?: string }).name ?? 'New instance',
      description: '',
      enabled: true,
      config: '{}',
    }))

    .on('GET', '/api/admin/content/page', ({ query }) => {
      const search = (query.get('search') ?? '').toLowerCase();
      const status = query.get('status');
      let items = data.CONTENT_ROWS;
      if (search) items = items.filter((r) => r.title.toLowerCase().includes(search));
      if (status && status !== 'all') items = items.filter((r) => r.status === status);
      const sort = query.get('sort') as 'title' | 'slug' | 'updated' | null;
      if (sort) {
        const key = sort === 'updated' ? 'updatedAt' : sort;
        const factor = query.get('dir') === 'desc' ? -1 : 1;
        items = [...items].sort((a, b) => factor * String(a[key]).localeCompare(String(b[key])));
      }
      return { items, nextCursor: null, total: items.length };
    })
    .on('GET', '/api/admin/content/counts', { post: data.CONTENT_ROWS.length })
    .on('GET', '/api/admin/content/tags', [{ tag: 'launch', count: 1 }])
    .on('GET', '/api/admin/content', { items: [], nextCursor: null })

    .on('GET', '/api/admin/tenant', data.WORKSPACE)
    // The SuperAdmin-only cross-tenant list, which is a different route from `/me/tenants`.
    .on('GET', '/api/admin/tenants', data.PLATFORM_TENANTS)
    .on('GET', '/api/admin/content/scheduled', { items: data.SCHEDULED })
    .on('GET', '/api/admin/audit', { items: [], nextCursor: null })
    // The workspace's AI providers and what a member may pick: none, so the platform default serves.
    .on('GET', '/api/admin/ai/providers', [])
    .on('GET', '/api/admin/ai/provider-choices', { providers: [], own: null })
    .on('GET', '/api/admin/ai/usage', { from: '2026-10-18', to: '2026-11-16', workspace: [], mine: [], own: null })
    // The tenant's AI agent policy (platform console): the defaults unless a test says otherwise.
    .on('GET', '/api/admin/ai/agent-policy', { maxTurns: 100, assistantMaxTurns: 10, compactAtTokens: 100000, prompts: {} })
    .on('GET', '/api/admin/ai/user-credentials', [])
    .on('GET', '/api/admin/ai/knowledge', { folder: '', folders: [], entries: [] })
    .on('GET', '/api/admin/openapi.json', { openapi: '3.1.0', info: { title: 'DCMS', version: '1' }, paths: {} })
    .on('POST', '/api/admin/content/:id/publish', { status: 'published' })
    .on('POST', '/api/admin/content/:id/unpublish', { status: 'draft' })
    .on('DELETE', '/api/admin/content/:id/schedule', { cancelled: 1 })
    .on('DELETE', '/api/admin/content/:id', {})
    .on('GET', '/api/admin/members', [])
    .on('GET', '/api/admin/invitations', [])
    .on('GET', '/api/admin/roles', [])
    .on('GET', '/api/admin/permissions/catalog', [])
    .on('GET', '/api/admin/sites', [])
    // The account page talks to identity, not admin-api, and carries no tenant.
    .on('GET', '/account/api/me', { email: 'ada@example.test', displayName: 'Ada Lovelace', forgejoUsername: null, hasGitPassword: false })
    .on('GET', '/account/api/ssh-keys', [])
    .on('GET', '/account/api/devices', [])
    // Desktop agents' tokens (ADR 0032) are admin-api's, listed on the same card.
    .on('GET', '/api/admin/me/agent-tokens', [])
    .on('GET', '/api/admin/me/account', { workspaces: [], canDelete: true })
    .on('GET', '/api/admin/ai/conversations', [])
    .on('POST', '/api/admin/sites/:id/packages/types', { files: {}, missing: [] })
    .on('GET', '/api/admin/sites/:id', {
      id: '11111111-1111-1111-1111-111111111111',
      name: 'Acme site',
      mode: 'ReactApp',
      slug: 'acme-site',
    })
    .on('GET', '/api/admin/sites/:id/publish-branches', [
      { branch: 'release', release: true, activeBuildId: null, domains: [] },
    ])
    .on('GET', '/api/admin/views', { views: [], defaultView: null })
    .on('GET', '/api/admin/domains', [])
    .on('GET', '/api/admin/domains/certificates', [])
    .on('GET', '/api/admin/domains/provisioned', []);

  return api;
}

/** The platform console's default world: an operator holding every platform permission. */
export function platformApi(options: { permissions?: string[]; isSuperAdmin?: boolean } = {}): MockApi {
  const api = new MockApi();
  // The whole shape `PlatformMe` declares, not just the two fields the permission checks read:
  // the topbar renders the operator's roles and email, and a fixture missing them crashes the
  // shell in a way that looks like a bug in the app.
  const me = {
    userId: OPERATOR_SUB,
    name: 'Ada Lovelace',
    email: 'ada@example.test',
    roles: options.isSuperAdmin ? ['SuperAdmin'] : ['PlatformOperator'],
    isSuperAdmin: options.isSuperAdmin ?? false,
    permissions: options.permissions ?? data.PLATFORM_PERMISSIONS,
  };

  api
    .on('GET', '/api/platform/me', me)
    .on('GET', '/api/platform/tenants', data.PLATFORM_TENANTS)
    .on('GET', '/api/platform/solutions', [])
    .on('GET', '/api/platform/solutions/workspaces/:id', [])
    .on('GET', '/api/platform/audit', data.PLATFORM_AUDIT)
    .on('GET', '/api/platform/audit/:id', data.PLATFORM_AUDIT_RECORD)
    .on('GET', '/api/platform/notifications', { items: [], unreadCount: 0, nextCursor: null })
    // The jobs ring in the top bar, on every page.
    .on('GET', '/api/platform/jobs', { items: [], nextCursor: null })
    .on('GET', '/api/platform/jobs/overview', { tenants: [], queues: [] })
    .on('GET', '/api/platform/certificates', [])
    .on('GET', '/api/platform/overview', data.PLATFORM_OVERVIEW)
    .on('GET', '/api/platform/growth', data.PLATFORM_GROWTH)
    .on('GET', '/api/platform/stores', { stores: [] })
    .on('GET', '/api/platform/purge/loki', [])
    .on('GET', '/api/platform/roles', [])
    .on('GET', '/api/platform/permissions/catalog', { permissions: [], readOnly: [] })
    // HealthSignals: the arrays are always present, empty when Prometheus did not answer.
    .on('GET', '/api/platform/health/signals', { reachable: false, services: [], targets: [] })
    .on('GET', '/api/platform/tenants/:id', async ({ route, params }) => {
      const row = data.PLATFORM_TENANTS.find((r) => r.tenantId === params.id);
      if (row) return data.platformTenantDetail(row);
      await route.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
      return undefined;
    })
    .on('GET', '/api/platform/tenants/:id/directory', data.PLATFORM_TENANT_DIRECTORY)
    .on('GET', '/api/platform/tenants/:id/environments', ({ params }) => data.platformTenantEnvironments(params.id))
    .on('GET', '/api/platform/tenants/:id/domains', ({ params, query }) =>
      data.platformTenantDomains(params.id).filter((d) => !query.get('environment') || d.environment.id === query.get('environment')))
    .on('POST', '/api/platform/tenants/:id/domains/:domainId/dns-check', {
      checkedAt: '2026-12-03T10:00:00Z',
      txt: { name: '_dcms-verify.www.acme.example', expected: 'dcms-verify=0f1e2d3c', found: [], matches: false },
      cnames: [], addresses: ['203.0.113.9'], platformAddresses: ['57.128.239.132'], pointsHere: false,
    })
    .on('POST', '/api/platform/tenants/:id/domains/:domainId/certificate/reissue', {})
    .on('GET', '/api/platform/tenants/:id/limits', data.PLATFORM_TENANT_LIMITS)
    .on('GET', '/api/platform/tenants/:id/features', data.PLATFORM_TENANT_FEATURES)
    .on('PUT', '/api/platform/tenants/:id/features', { appsSwitchedOff: 1, appsSwitchedOn: 1 })
    .on('GET', '/api/platform/settings', data.PLATFORM_SETTINGS)
    .on('GET', '/api/platform/plugins/releases', data.PLATFORM_PLUGIN_RELEASES)
    .on('PUT', '/api/platform/plugins/releases/:id/:version/support', {})
    .on('PUT', '/api/platform/settings', {})
    .on('PUT', '/api/platform/tenants/:id/limits', {})
    .on('POST', '/api/platform/tenants/:id/usage/recalculate', {})
    .on('PUT', '/api/platform/tenants/:id/storage-quota', {})
    .on('GET', '/api/platform/tenants/:id/ai-agent-policy', {
      maxTurns: null,
      defaultMaxTurns: 100,
      maxMaxTurns: 500,
      assistantMaxTurns: null,
      defaultAssistantMaxTurns: 10,
      maxAssistantMaxTurns: 100,
      compactAtTokens: null,
      defaultCompactAtTokens: 100000,
      minCompactAtTokens: 20000,
      maxCompactAtTokens: 800000,
      prompts: {},
      serverPrompts: [
        {
          key: 'chatbot',
          title: 'Site chatbot',
          usedFor: 'Every reply of the website chatbot.',
          placeholders: ['botName'],
          text: 'You are {{botName}}, a helpful assistant embedded on a website, chatting with a visitor.',
        },
      ],
    })
    .on('PUT', '/api/platform/tenants/:id/ai-agent-policy', {})
    .on('POST', '/api/platform/tenants/:id/suspend', {})
    .on('POST', '/api/platform/tenants/:id/resume', {})
    .on('POST', '/api/platform/tenants', {
      tenantId: 'aaaaaaaa-0000-0000-0000-000000000009', slug: 'initech', name: 'Initech', ownerEmail: 'boss@initech.example',
      invitationLink: 'https://admin.example.test/invite/accept?token=t0k3n', invitationExpiresAt: '2026-12-11T09:00:00Z',
    })
    .on('PATCH', '/api/platform/tenants/:id', { name: 'Renamed' })
    .on('POST', '/api/platform/tenants/:id/transfer', { ownerEmail: 'editor@acme.example' })
    .on('POST', '/api/platform/tenants/:id/schedule-deletion', { purgeAt: '2027-01-03T09:00:00Z' })
    .on('POST', '/api/platform/tenants/:id/restore', {});

  return api;
}

export { data };
