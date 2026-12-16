/**
 * The dataset every admin spec starts from.
 *
 * <p>Written from the response types the SPA declares (each feature's `api.ts`), because that is
 * the contract these tests are actually about: what the console does with a shape. A spec that
 * needs different data overrides one route rather than editing this — see `MockApi.on`.</p>
 */

export const TENANT = { tenantId: 'aaaaaaaa-0000-0000-0000-000000000001', slug: 'acme', name: 'Acme Studio' };
export const OTHER_TENANT = { tenantId: 'aaaaaaaa-0000-0000-0000-000000000002', slug: 'globex', name: 'Globex' };

/** Every tenant permission key the console knows. The default operator holds all of them. */
export const ALL_TENANT_PERMISSIONS = [
  'tenant:settings', 'members:manage', 'roles:manage', 'domains:manage', 'plugins:manage',
  'media:read', 'media:write', 'site:edit', 'site:publish', 'ai:settings', 'ai:knowledge', 'analytics:read',
  'content:read', 'content:write', 'content:publish', 'chat:read', 'chat:manage',
  'audit:read', 'audit:export', 'environments:manage', 'environments:promote', 'environments:commit',
];

/** GET /api/admin/environments for a workspace with production alone (ADR 0028). */
export const ENVIRONMENTS_OFF = {
  enabled: false,
  workspaceId: TENANT.tenantId,
  environments: [
    { id: TENANT.tenantId, name: 'production', order: 0, purpose: 'stage', isProduction: true, promotesFrom: [], isMember: true },
  ],
};

/** GET /api/admin/plugin-ui: plugins with screens, where their UI lives, and their instances. */
export const PLUGIN_UI = [
  {
    pluginId: 'forms', name: 'Forms', icon: 'Inbox', source: 'builtin',
    module: { kind: 'builtin', key: 'Dcms.Plugins.Forms' },
    screens: [
      {
        id: 'inbox', title: 'Inbox', titles: { cs: 'Doručené' }, description: null, scope: 'plugin',
        icon: 'Inbox', permission: 'content:read', section: 'work', allowed: true,
      },
    ],
    instances: [{ id: 'cccccccc-0000-0000-0000-0000000000f1', slug: 'contact', name: 'Contact', enabled: true }],
  },
  {
    pluginId: 'live-chat', name: 'Live Chat', icon: 'MessagesSquare', source: 'builtin',
    module: { kind: 'builtin', key: 'Dcms.Plugins.LiveChat' },
    screens: [
      {
        id: 'console', title: 'Conversations', titles: null, description: null, scope: 'plugin',
        icon: 'MessagesSquare', permission: 'chat:read', section: 'work', allowed: true,
      },
    ],
    // Installed, but switched off: its app says so instead of rendering the screen.
    instances: [{ id: 'cccccccc-0000-0000-0000-0000000000f2', slug: 'chatbot', name: 'Chatbot', enabled: false }],
  },
  {
    pluginId: 'dcms.blog', name: 'Blog', icon: 'Newspaper', source: 'builtin',
    module: { kind: 'builtin', key: 'Dcms.Plugins.Blog' },
    // What every plugin declares: its settings, provided by its module (#337).
    screens: [
      {
        id: 'settings', title: 'Settings', titles: { cs: 'Nastavení' }, description: null, scope: 'instance',
        icon: 'Settings', permission: 'plugins:manage', section: 'admin', allowed: true,
      },
    ],
    instances: [{ id: 'cccccccc-0000-0000-0000-000000000001', slug: 'press-room', name: 'Press room', enabled: true }],
  },
];

/** GET /api/admin/forms: the Forms inbox's instances and their forms. */
export const FORMS_INSTANCES = [
  {
    instanceId: 'cccccccc-0000-0000-0000-0000000000f1', slug: 'contact', name: 'Contact', enabled: true,
    forms: [
      {
        name: 'contact', title: 'Contact us', notifyRecipients: [], totalCount: 1, unhandledCount: 1,
        fields: [
          { name: 'email', label: 'Email', type: 'email', required: true },
          { name: 'message', label: 'Message', type: 'textarea', required: true },
        ],
      },
    ],
  },
];

export const FORM_SUBMISSIONS = {
  items: [
    {
      id: 'dddddddd-0000-0000-0000-0000000000f1', formName: 'contact',
      data: { email: 'ada@example.test', message: 'Do you ship to Brno?' },
      submittedAt: '2026-09-30T09:00:00Z', handledAt: null, userAgent: null,
    },
  ],
  page: 1, pageSize: 25, totalCount: 1,
};

export const NAVIGATION = {
  items: [
    { to: '/', labelKey: 'nav.dashboard', icon: 'LayoutDashboard', group: 'overview', label: null },
    { to: '/sites', labelKey: 'nav.sites', icon: 'PanelsTopLeft', group: 'manage', label: null },
    { to: '/content', labelKey: 'nav.content', icon: 'FileText', group: 'manage', label: null },
    { to: '/media', labelKey: 'nav.media', icon: 'Image', group: 'manage', label: null },
    // Every enabled instance is an app (#337). `label` is the tenant's name for it and is
    // deliberately not an i18n key — the case the hard-coded nav array could not express, so it
    // is the case the shell spec asserts on. Under it, its work: its content collections and the
    // plugin's own screens, in their own titles, translated by the plugin.
    {
      to: '/apps/press-room', labelKey: null, icon: 'Newspaper', group: 'apps', label: 'Press room', detail: 'Blog',
      children: [{ to: '/apps/press-room/content/post', label: 'Post' }],
    },
    {
      to: '/apps/contact', labelKey: null, icon: 'Inbox', group: 'apps', label: 'Contact', detail: 'Forms',
      children: [{ to: '/apps/contact/inbox', label: 'Inbox', labels: { cs: 'Doručené' } }],
    },
    {
      to: '/apps/analytics', labelKey: null, icon: 'TrendingUp', group: 'apps', label: 'Analytics', detail: 'Analytics',
      children: [{ to: '/apps/analytics/dashboard', label: 'Dashboard', labels: { cs: 'Přehled' } }],
    },
    { to: '/plugins', labelKey: 'nav.installed', icon: 'Plug', group: 'extend', label: null },
    { to: '/marketplace', labelKey: 'nav.marketplace', icon: 'Store', group: 'extend', label: null },
    // One Settings entry over seven sections; the SPA draws that sub-navigation itself.
    { to: '/settings', labelKey: 'nav.settings', icon: 'Settings', group: 'workspace', label: null },
  ],
};

export const FOLDER_BRAND = 'bbbbbbbb-0000-0000-0000-000000000001';
export const FOLDER_PRESS = 'bbbbbbbb-0000-0000-0000-000000000002';

export const MEDIA_FOLDERS = [
  { id: FOLDER_BRAND, name: 'Brand', parentId: null, createdAt: '2026-08-01T09:00:00Z', assetCount: 1 },
  { id: FOLDER_PRESS, name: 'Press kit', parentId: null, createdAt: '2026-08-02T09:00:00Z', assetCount: 0 },
];

export const ASSET_LOGO = 'dddddddd-0000-0000-0000-000000000001';
export const ASSET_LOOSE = 'dddddddd-0000-0000-0000-000000000002';

export const MEDIA_ASSETS = [
  {
    id: ASSET_LOGO, category: 'Image', fileName: 'logo.png', status: 'Ready',
    sizeBytes: 20_480, folderId: FOLDER_BRAND, createdAt: '2026-08-01T10:00:00Z',
    variantBytes: 4_096, variantCount: 2, width: 512, height: 512,
    originalDeleted: false, canDeleteOriginal: true,
  },
  {
    id: ASSET_LOOSE, category: 'Image', fileName: 'unfiled-shot.png', status: 'Ready',
    sizeBytes: 51_200, folderId: null, createdAt: '2026-08-03T10:00:00Z',
    variantBytes: 8_192, variantCount: 2, width: 1024, height: 768,
    // Not offered: say its copies are still being made. The bulk bar must not count it.
    originalDeleted: false, canDeleteOriginal: false,
  },
];

export const MEDIA_USAGE = {
  originalBytes: 71_680, variantBytes: 12_288, totalBytes: 83_968, quotaBytes: 5 * 1024 ** 3,
  assetCount: 2, folderCount: 2,
  byCategory: [{ category: 'Image', count: 2, originalBytes: 71_680 }],
};

export const USAGE = {
  measuredAt: new Date(Date.now() - 3 * 3600_000).toISOString(),
  totalBytes: 6 * 1024 ** 2,
  quotaBytes: 5 * 1024 ** 3,
  mediaBytes: 83_968,
  categories: [
    {
      key: 'dynamicApps', bytes: 4 * 1024 ** 2,
      items: [
        { key: 'records', label: 'Records', kind: 'database', bytes: 3 * 1024 ** 2, rows: 12_400 },
        { key: 'automation', label: 'Automation runs', kind: 'database', bytes: 1024 ** 2, rows: 310 },
      ],
    },
    {
      key: 'sites', bytes: 2 * 1024 ** 2 - 83_968,
      items: [
        { key: 'site:aaaaaaaa-0000-0000-0000-000000000001:history', label: 'Marketing', kind: 'files', bytes: 1024 ** 2 },
        { key: 'site:aaaaaaaa-0000-0000-0000-000000000001:git', label: 'Marketing', kind: 'git', bytes: 1024 ** 2 - 83_968 },
      ],
    },
    {
      key: 'media', bytes: 83_968,
      items: [{ key: 'originals', label: 'Original files', kind: 'files', bytes: 83_968 }],
    },
  ],
};

export const INSTANCE_BLOG = 'cccccccc-0000-0000-0000-000000000001';

export const PLUGIN_INSTANCES = [
  {
    id: INSTANCE_BLOG, pluginId: 'dcms.blog', slug: 'press-room', name: 'Press room',
    description: 'Announcements and releases', enabled: true, config: '{}',
  },
];

export const PLUGIN_CATALOG = [
  {
    id: 'dcms.blog', name: 'Blog', version: '1.4.0', description: 'Posts with tags and scheduling.',
    allowMultipleInstances: true, configJsonSchema: '{"type":"object","properties":{}}',
    permissions: [{ action: 'content:write', displayName: 'Write content' }],
    dependencies: [], publicConfigKeys: [],
    contentTypes: [
      {
        name: 'post', searchable: true, slugField: 'slug', customFields: null,
        fields: [
          { name: 'title', type: 'Text', required: true },
          { name: 'body', type: 'RichText', required: false },
          { name: 'tags', type: 'Tags', required: false },
          // A list of pictures: a Json array of asset ids, as Events' photos are.
          { name: 'photos', type: 'Json', required: false, reference: { mediaCategory: 'Image' } },
          { name: 'cover', type: 'MediaRef', required: false, reference: { mediaCategory: 'Image' } },
        ],
      },
    ],
  },
];

/** The Press room instance's data sets (GET /api/admin/plugins/press-room/_data). */
export const PLUGIN_DATA_SETS = [
  {
    id: 'subscribers', title: 'Subscribers', description: 'People who asked for new posts by email.',
    icon: 'Users', platform: false, canWrite: true,
    columns: [
      { key: 'email', label: 'Email', kind: 'email', sortable: true, primary: true, filterable: true },
      { key: 'name', label: 'Name', kind: 'text', sortable: true, primary: false },
      { key: 'confirmed', label: 'Confirmed', kind: 'boolean', sortable: false, primary: false },
    ],
    itemSchema: { type: 'object', properties: { name: { type: 'string', title: 'Name' } } },
    filters: [{ key: 'confirmed', label: 'Status', options: [{ value: 'yes', label: 'Confirmed' }, { value: 'no', label: 'Pending' }] }],
    actions: [{ id: 'confirm', label: 'Confirm', risk: 'safe', bulk: true, description: null, inputSchema: null }],
    searchable: true, canCreate: false, canUpdate: true, canDelete: true, canDownload: false,
    defaultSort: 'email', defaultDescending: false,
  },
];

export const PLUGIN_DATA_ROWS = [
  { key: 's1', title: null, values: { email: 'ada@example.test', name: 'Ada', confirmed: true } },
  { key: 's2', title: null, values: { email: 'max@example.test', name: 'Max', confirmed: false } },
];

export const MARKETPLACE = {
  items: [
    {
      id: 'dcms.blog', name: 'Blog', version: '1.4.0', summary: 'Posts with tags and scheduling.',
      description: 'A blog with drafts, scheduled publishing and a tag vocabulary.',
      category: 'Content', tags: ['content', 'writing'], icon: 'Newspaper', allowMultiple: true, allowed: true,
      permissions: [{ key: 'content:write', displayName: 'Write content' }],
      contentTypes: ['post'], dependencies: [],
      instanceCount: 1, enabledCount: 1, installed: true, source: 'builtin',
    },
    {
      id: 'dcms.forms', name: 'Forms', version: '2.0.1', summary: 'Collect submissions from a site.',
      description: 'Public forms with spam control and optional notification email.',
      category: 'Engagement', tags: ['forms'], icon: 'ClipboardList', allowMultiple: true, allowed: true,
      permissions: [
        { key: 'forms:read', displayName: 'Read submissions' },
        { key: 'forms:manage', displayName: 'Manage forms' },
      ],
      contentTypes: [], dependencies: [],
      instanceCount: 0, enabledCount: 0, installed: false, source: 'builtin',
    },
  ],
};

export const CONTENT_ROWS = [
  {
    id: 'eeeeeeee-0000-0000-0000-000000000001', contentType: 'post', slug: 'hello-world',
    title: 'Hello, world', status: 'Published', updatedAt: '2026-09-01T08:00:00Z',
    publishedAt: '2026-09-01T09:00:00Z', scheduledPublishAt: null,
  },
  {
    id: 'eeeeeeee-0000-0000-0000-000000000002', contentType: 'post', slug: 'launch-notes',
    title: 'Launch notes', status: 'Draft', updatedAt: '2026-09-05T08:00:00Z',
    publishedAt: null, scheduledPublishAt: '2026-09-20T08:00:00Z',
  },
];

/** `GET /admin/tenant` — the workspace, as its own settings page reads it. */
export const WORKSPACE = {
  tenantId: TENANT.tenantId,
  slug: TENANT.slug,
  name: TENANT.name,
  status: 'Active',
  createdAt: '2026-01-04T09:00:00Z',
  owners: [{ userId: '11111111-1111-1111-1111-111111111111', email: 'ada@example.test' }],
  isOwner: true,
  members: [
    { membershipId: '88888888-0000-0000-0000-000000000001', userId: '11111111-1111-1111-1111-111111111111', email: 'ada@example.test' },
  ],
  counts: { members: 1, sites: 0, domains: 0, mediaAssets: 2, contentItems: 2 },
};

export const SCHEDULED = [
  {
    scheduleId: '77777777-0000-0000-0000-000000000001',
    itemId: CONTENT_ROWS[1].id,
    instanceId: INSTANCE_BLOG,
    instanceName: 'Press room',
    pluginId: 'dcms.blog',
    contentType: 'post',
    slug: 'launch-notes',
    // Deliberately not the row's own title: the queue shows the version that is QUEUED, and an
    // author who has kept writing since scheduling should see the headline that is going out.
    title: 'Launch notes, as approved',
    status: 'Draft',
    publishAt: '2026-09-20T08:00:00Z',
  },
];

export const NOTIFICATIONS = {
  items: [
    {
      id: 'ffffffff-0000-0000-0000-000000000001', kind: 'site.published', severity: 'Success',
      titleKey: 'notifications.kinds.site.published.title',
      bodyKey: 'notifications.kinds.site.published.body',
      paramsJson: '{"site":"acme-site"}', linkPath: '/sites',
      resourceType: 'site', resourceId: null, actorUserId: null,
      createdAt: '2026-09-07T11:00:00Z', readAt: null, dismissedAt: null,
    },
  ],
  unreadCount: 1,
  nextCursor: null,
};

/** Platform console fixtures. */
export const PLATFORM_PERMISSIONS = [
  'platform:overview:read', 'platform:tenants:read', 'platform:tenants:write', 'platform:tenants:lifecycle',
  'platform:users:read', 'platform:audit:read', 'platform:observability:read',
  'platform:logs:read', 'platform:roles:manage', 'platform:certificates:manage', 'platform:ratelimits:manage', 'platform:settings:manage',
  'platform:notifications:read', 'platform:ops:act', 'platform:jobs:read', 'platform:jobs:manage',
];

/** The console's tenant row carries a count per thing a tenant has; nothing is optional. */
const tenantRow = (t: typeof TENANT, status: string, createdAt: string) => ({
  tenantId: t.tenantId,
  slug: t.slug,
  name: t.name,
  status,
  createdAt,
  members: 3,
  domains: 1,
  verifiedDomains: 1,
  sites: 2,
  contentItems: 12,
  publishedItems: 9,
  mediaAssets: 2,
  enabledPlugins: 1,
  visitorAccounts: 0,
  formSubmissions: 4,
  storageBytes: 83_968,
  quotaBytes: 5 * 1024 ** 3,
  usageBytes: 6 * 1024 ** 2,
  workspaceId: null,
  environment: null,
  deletionScheduledAt: null as string | null,
  purgeAt: null as string | null,
});

export const PLATFORM_TENANTS = [
  tenantRow(TENANT, 'Active', '2026-01-04T09:00:00Z'),
  tenantRow(OTHER_TENANT, 'Suspended', '2026-02-11T09:00:00Z'),
];

/** GET /api/platform/tenants/{id}: the row, the media split, the usage snapshot. */
export const platformTenantDetail = (row: (typeof PLATFORM_TENANTS)[number]) => ({
  tenant: row,
  originalBytes: 71_680,
  variantBytes: 12_288,
  usage: { measuredAt: USAGE.measuredAt, totalBytes: USAGE.totalBytes, categories: USAGE.categories },
});

export const PLATFORM_TENANT_DIRECTORY = {
  domains: [
    { hostname: 'acme.dcms.highgeek.eu', verified: true, primary: true, createdAt: '2026-01-04T09:00:00Z' },
    { hostname: 'www.acme.example', verified: false, primary: false, createdAt: '2026-03-01T09:00:00Z' },
  ],
  members: [
    { userId: '11111111-0000-0000-0000-000000000001', email: 'owner@acme.example', createdAt: '2026-01-04T09:00:00Z', roles: ['Owner'] },
    { userId: '11111111-0000-0000-0000-000000000002', email: 'editor@acme.example', createdAt: '2026-02-04T09:00:00Z', roles: [] },
  ],
  plugins: [
    { id: 'cccccccc-0000-0000-0000-000000000001', pluginId: 'blog', name: 'Press room', slug: 'press-room', enabled: true, createdAt: '2026-01-05T09:00:00Z' },
  ],
};

/** Production (the tenant's own id) and a staging copy of it. */
export const PLATFORM_TENANT_STAGING_ID = 'eeeeeeee-0000-0000-0000-000000000002';
export const platformTenantEnvironments = (tenantId: string) => [
  {
    id: tenantId, name: 'production', order: 0, purpose: 'stage', isProduction: true, ready: true,
    forkedFrom: null, promotesFrom: ['staging'], createdAt: '2026-01-04T09:00:00Z',
    sites: 2, domains: 2, apps: 1, liveFunctionApps: 1,
  },
  {
    id: PLATFORM_TENANT_STAGING_ID, name: 'staging', order: 1, purpose: 'stage', isProduction: false, ready: true,
    forkedFrom: 'production', promotesFrom: [], createdAt: '2026-06-01T09:00:00Z',
    sites: 1, domains: 1, apps: 1, liveFunctionApps: 0,
  },
];

const noCertificate = { state: 'none', coveredBy: null, source: null, issuer: null, notAfter: null, lastError: null, failures: 0, reissueRequested: false };
/** One domain in each state the console tells apart: serving under the wildcard, pending, failing, unlinked. */
export const platformTenantDomains = (tenantId: string) => [
  {
    id: 'dddddddd-0000-0000-0000-000000000001', hostname: 'acme.dcms.highgeek.eu',
    environment: { id: tenantId, name: 'production' }, kind: 'provided', primary: true, branch: null,
    createdAt: '2026-01-04T09:00:00Z', verifiedAt: '2026-01-04T09:00:00Z', txt: null,
    site: { id: 'ssssssss-0000-0000-0000-000000000001', name: 'Acme website' }, notServing: null,
    certificate: { ...noCertificate, state: 'wildcard', coveredBy: '*.dcms.highgeek.eu', source: 'DcmsManaged' },
  },
  {
    id: 'dddddddd-0000-0000-0000-000000000002', hostname: 'www.acme.example',
    environment: { id: tenantId, name: 'production' }, kind: 'custom', primary: false, branch: null,
    createdAt: '2026-03-01T09:00:00Z', verifiedAt: null,
    txt: { name: '_dcms-verify.www.acme.example', value: 'dcms-verify=0f1e2d3c' },
    site: null, notServing: 'unverified', certificate: noCertificate,
  },
  {
    id: 'dddddddd-0000-0000-0000-000000000003', hostname: 'shop.acme.example',
    environment: { id: tenantId, name: 'production' }, kind: 'custom', primary: false, branch: null,
    createdAt: '2026-03-02T09:00:00Z', verifiedAt: '2026-03-02T10:00:00Z', txt: null,
    site: { id: 'ssssssss-0000-0000-0000-000000000001', name: 'Acme website' }, notServing: null,
    certificate: { ...noCertificate, failures: 3, lastError: 'ACME challenge failed: connection refused' },
  },
  {
    id: 'dddddddd-0000-0000-0000-000000000004', hostname: 'staging.acme.example',
    environment: { id: PLATFORM_TENANT_STAGING_ID, name: 'staging' }, kind: 'custom', primary: false, branch: null,
    createdAt: '2026-06-02T09:00:00Z', verifiedAt: '2026-06-02T10:00:00Z', txt: null,
    site: null, notServing: 'unlinked', certificate: noCertificate,
  },
];

/** A few limits as admin-api lists them: one overridden, one unlimited by default, one with use. */
export const PLATFORM_TENANT_LIMITS = [
  { key: 'ai.tokensPerDay', group: 'AI usage', title: 'Tokens per day', description: 'AI tokens the whole workspace may use in a day.', unit: 'tokens', default: 5_000_000, min: 0, max: 1_000_000_000, value: null, used: null },
  { key: 'workspace.environments', group: 'Workspace size', title: 'Environments', description: 'Production included.', unit: 'environments', default: 10, min: 1, max: 50, value: 3, used: 2 },
  { key: 'workspace.sites', group: 'Workspace size', title: 'Sites', description: 'Sites in each environment.', unit: 'sites', default: null, min: 0, max: 10_000, value: null, used: 2 },
];

/** A workspace's features (ADR 0043): one overridden, the rest following the platform. */
export const PLATFORM_TENANT_FEATURES = [
  {
    key: 'plugins.denied', title: 'Plugins not offered', description: 'Their apps stop working, with their data kept, until allowed again.',
    kind: 'list', choices: [{ value: 'blog', label: 'Blog' }, { value: 'forms', label: 'Forms' }], default: [], value: ['forms'],
  },
  {
    key: 'domains.custom', title: 'Own domains', description: 'May add domains of its own; provided addresses are always allowed.',
    kind: 'bool', choices: null, default: true, value: null,
  },
];

/** Platform settings as platform-api lists them (ADR 0043): one overridden, one at its default. */
/** Plugin versions the platform released (ADR 0047): a current major and an older one ending. */
export const PLATFORM_PLUGIN_RELEASES = [
  {
    pluginId: 'forms', version: '2.0.0', major: 2, source: 'builtin', publishedAt: '2026-12-01T00:00:00Z',
    previousSupportDays: 90, supportEndsAt: null, supportEndsOverride: null, overriddenBy: null, overriddenAt: null,
  },
  {
    pluginId: 'forms', version: '1.4.0', major: 1, source: 'builtin', publishedAt: '2026-06-01T00:00:00Z',
    previousSupportDays: 90, supportEndsAt: '2027-03-01T00:00:00Z', supportEndsOverride: null, overriddenBy: null, overriddenAt: null,
  },
];

export const PLATFORM_SETTINGS = [
  {
    key: 'tenants.deletionGraceDays', group: 'Workspaces', title: 'Deletion grace period',
    description: 'Days a deleted workspace stays suspended, and can be restored, before it is purged.',
    kind: 'int', default: 30, min: 1, max: 365, options: null, value: 14,
    updatedAt: '2026-12-01T10:00:00Z', updatedBy: 'ops@highgeek.test',
  },
  {
    key: 'signup.mode', group: 'Who may join', title: 'Sign-up',
    description: 'Who may create a platform account.',
    kind: 'enum', default: 'open', min: null, max: null, options: ['open', 'invite', 'closed'], value: null,
    updatedAt: null, updatedBy: null,
  },
];

export const PLATFORM_OVERVIEW = {
  tenants: 2,
  activeTenants: 1,
  suspendedTenants: 1,
  sites: 3,
  contentItems: 24,
  publishedItems: 18,
  mediaAssets: 2,
  storageBytes: 83_968,
  members: 7,
};

export const PLATFORM_GROWTH = [
  { day: '2026-09-06', newTenants: 0, newUsers: 1, newSites: 0, newContent: 3 },
  { day: '2026-09-07', newTenants: 1, newUsers: 2, newSites: 1, newContent: 5 },
];

export const PLATFORM_AUDIT = {
  items: [
    {
      id: '99999999-0000-0000-0000-000000000001', occurredAt: '2026-09-07T10:00:00Z',
      action: 'tenant.suspend', category: 'tenancy', outcome: 'success', severity: 2,
      actorKind: 'User', actorDisplay: 'Ada Lovelace', actorAttribution: 'propagated',
      resourceType: 'tenant', resourceLabel: 'globex', service: 'admin-api',
      statusCode: 200, traceId: 'abcdef0123456789abcdef0123456789',
      correlationId: 'corr-1', seq: 42,
    },
  ],
  hasMore: false,
  nextCursor: null,
};

/** GET /api/platform/audit/:id — the row above, in full, as platform-api scrubs it. */
export const PLATFORM_AUDIT_RECORD = {
  ...PLATFORM_AUDIT.items[0],
  eventId: '99999999-0000-0000-0000-0000000000e1', recordedAt: '2026-09-07T10:00:01Z',
  isSandbox: false, actorId: '11111111-0000-0000-0000-000000000001', actorRef: null,
  subjectUserId: null, resourceId: 'globex-id', serviceInstance: 'a1b2c3', producerSeq: 7,
  httpMethod: 'POST', route: '/api/admin/tenants/{id}/suspend', ipAddress: '203.0.113.9',
  ipTrusted: false, userAgent: 'Mozilla/5.0 (e2e)', causationId: null, spanId: '0123456789abcdef',
  metadata: JSON.stringify({ reason: 'unpaid', client_secret: '[withheld]' }),
  changes: JSON.stringify([
    { field: 'Status', before: 'Active', after: 'Suspended', redacted: false },
    { field: 'ApiKey', before: null, after: null, redacted: true },
  ]),
  redactionVersion: 1, schemaVersion: 1, chainKey: '00000000-0000-0000-0000-000000000000',
  period: '2026-09-01', hashVersion: 2, prevHash: 'aa'.repeat(32), hash: 'bb'.repeat(32),
};

/** GET /api/admin/marketplace/:id/reference — a plugin's developer reference. */
export const PLUGIN_REFERENCE = {
  id: 'forms', name: 'Forms', version: '1.0.0', description: 'Visitor forms and their submissions.',
  source: 'builtin', sdkMajor: 1,
  packages: [
    { id: 'Dcms.PluginSdk.Abstractions', purpose: 'The plugin SDK: every plugin builds against it.' },
    { id: 'Dcms.Plugins.Forms.Api', purpose: 'Reference this to call the plugin, handle its events or intercept its hooks.' },
  ],
  provides: [{
    id: 'forms.submissions@1', description: 'Stored submissions of a Forms instance.',
    clrType: 'Dcms.Plugins.Forms.Api.IFormSubmissions', assembly: 'Dcms.Plugins.Forms.Api', providers: ['forms'],
    operations: [{
      name: 'List', method: 'ListAsync', risk: 'read', permission: 'content:read',
      exposed: ['plugins', 'admin', 'ai'], returnsExternalText: true, description: 'Newest-first page of submissions.',
      inputType: 'SubmissionQuery', outputType: 'Task<SubmissionPage>',
      inputSchema: { type: 'object', properties: { formName: { type: ['string', 'null'] }, page: { type: 'integer' } } },
      outputSchema: { type: 'object' },
    }],
    events: [{ name: 'form.submitted', clrType: 'FormSubmitted', schema: { type: 'object' } }],
    hooks: [{ name: 'forms.submitting', clrType: 'FormSubmitting', schema: { type: 'object' } }],
  }],
  consumes: [{ contractId: 'visitors.identity@1', optional: true, bindingConfigKey: null, providers: ['visitor-auth'] }],
  subscribes: [], intercepts: [], jobs: [], contentTypes: [],
  config: { type: 'object', properties: { forms: { type: 'array' } } },
  publicConfigKeys: [], permissions: [{ key: 'plugin:forms:manage', displayName: 'Manage forms' }],
  cSharp: '// dotnet add package Dcms.Plugins.Forms.Api\nusing Dcms.Plugins.Forms.Api;\n\nconsumes: [ContractRequirement.Of<IFormSubmissions>()],\nintercepts: [HookSubscription.Of<FormSubmitting, MyInterceptor>(priority: 0)],',
};

/** A job that has succeeded, as GET /api/admin/jobs/:id shows it once a followed job has ended. */
export const finishedJob = (id: string, result: unknown = {}) => ({
  id, tenantId: TENANT.tenantId, tenantSlug: null, tenantName: null, parentId: null,
  kind: 'test.job', lane: 'tenant', source: 'admin-api', titleKey: 'jobs.kinds.environmentCommit.title', params: {},
  status: 'Succeeded', done: 1, total: 1, stageKey: null, errorKey: null, errorDetail: null, linkPath: null,
  cancelable: false, cancelRequested: false, retryable: false, attempts: 1, maxAttempts: 1, actorUserId: null,
  createdAt: '2026-12-10T10:00:00Z', startedAt: '2026-12-10T10:00:01Z', finishedAt: '2026-12-10T10:00:02Z', updatedAt: '2026-12-10T10:00:02Z',
  seq: 2, origin: { actorKind: 'User', actorName: null, service: null, traceId: null }, routine: false, links: [], result,
});
