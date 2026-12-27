import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { createContext, useContext, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { toastApiError } from '@dcms/ui';
import { api } from '../../lib/api';
import { runtimeConfig } from '../../runtime-config';
import { adminHeaders, getCurrentEnvironment, switchEnvironment } from '../../tenants';

/** One environment of the workspace (ADR 0028): a dimension of the tenant, production's id the tenant's. */
export interface Environment {
  id: string;
  name: string;
  order: number;
  /** `service`: before lanes (ADR 0046); converted at deploy into a stage of a lane of its own. */
  purpose: 'stage' | 'feature' | 'service';
  isProduction: boolean;
  /** Its lane (ADR 0046): the main lane's id is the workspace's. */
  laneId: string;
  /** The environments allowed to deploy configuration into this one. */
  promotesFrom: string[];
  /** What a feature environment branched from, and merges back into. */
  forkedFrom: string | null;
  /** Deploying from it offers only the migrations cut in it. */
  mergesOwnChangesOnly: boolean;
  /** Deleted once everything it cut is deployed into what it branched from. */
  deleteWhenMerged: boolean;
  /** Whether the caller holds a role there, and so can open it. */
  isMember: boolean;
  /** False while the copy it starts as is being made: nothing may open it until then. */
  ready: boolean;
  /** The copy's steps as they go (and as they went, once it is ready). */
  setup: SetupStep[] | null;
  /** The configuration repository's branch it follows, once the workspace is held in git (ADR 0044). */
  branch?: string | null;
  headCommit?: string | null;
  /** Configuration branches (globs) it takes deployments from, besides environments (ADR 0044 GC4.3). */
  branchSources?: string | null;
  /** What it deploys by itself when checked: environments or branches, by name (GC4.4). */
  autoDeployFrom?: string | null;
  /** Approvals a deployment into it needs, on a deploy request (GC4.3). */
  requiredApprovals?: number;
}

/** One step of making an environment: a kind of configuration (`kind:sites`) or a scope of data (`data:…`). */
export interface SetupStep {
  key: string;
  state: 'waiting' | 'running' | 'done';
  done: number;
  total: number | null;
  /** What it is copying right now. */
  item: string | null;
}

export interface Environments {
  /** More than production. */
  enabled: boolean;
  workspaceId: string;
  environments: Environment[];
  /** The lanes, the main lane first (ADR 0046). */
  lanes: Lane[];
}

/** A lane of environments (ADR 0046): the stages one thing goes live through. */
export interface Lane {
  id: string;
  name: string;
  /** A token of @dcms/ui's LANE_COLORS. */
  color: string;
  order: number;
  isMain: boolean;
}

/**
 * The workspace's environments, asked for without the environment header: the list is how a
 * member finds one they can open, so it has to answer when the selected one is gone or closed to them.
 */
export function useEnvironments() {
  return useQuery({
    queryKey: ['environments'],
    queryFn: async () => {
      const { 'X-Dcms-Environment': _, ...headers } = await adminHeaders();
      const res = await fetch(`${runtimeConfig.adminApiBase}/admin/environments`, { headers });
      if (!res.ok) throw new Error(`environments failed: ${res.status}`);
      return (await res.json()) as Environments;
    },
  });
}

/**
 * The environment this browser remembers, once the workspace no longer has it (deleted, or the
 * workspace reset): every request naming it answers 404, so the console falls back to production.
 */
export function useForgetGoneEnvironment(): void {
  const environments = useEnvironments();
  const remembered = getCurrentEnvironment();
  const gone = !!remembered && !!environments.data && !environments.data.environments.some((e) => e.name === remembered);
  useEffect(() => {
    if (gone) switchEnvironment(null);
  }, [gone]);
}

/** Every change here also changes what the switchers list. */
function useEnvironmentMutation<TInput, TResult = unknown>(fn: (input: TInput) => Promise<TResult>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: ['environments'] });
      void qc.invalidateQueries({ queryKey: ['solutions'] });
      void qc.invalidateQueries({ queryKey: ['me-tenants'] });
      // Environments joins the Workspace menu once there are stages (ADR 0048).
      void qc.invalidateQueries({ queryKey: ['navigation'] });
    },
  });
}

/** ADR 0048: environments switched on, the workspace's service line named (its repository renamed to match). */
export const useEnableEnvironments = () =>
  useEnvironmentMutation((name: string) => api.post<{ lane: Lane; repository: string | null }>('/admin/environments/enable', { name }));

/** The repository name a service line gets, as the server makes it (LaneRepos.Slug). */
export function laneRepoName(name: string): string {
  const slug = name
    .trim()
    .toLowerCase()
    .normalize('NFD')
    .replace(/[\u0300-\u036f]/g, '')
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-|-$/g, '')
    .slice(0, 60)
    .replace(/-$/, '');
  return slug || 'lane';
}

/** A new environment: a copy of `from`'s configuration (production when absent), and of the `copy` data scopes too. */
export const useAddEnvironment = () =>
  useEnvironmentMutation((body: {
    name: string;
    from?: string;
    copy?: string[];
    feature?: boolean;
    deleteWhenMerged?: boolean;
    service?: boolean;
    /** Without the source's configuration: apps, roles and sites are set up by hand or deployed in. */
    empty?: boolean;
    /** The lane a stage goes into (main when absent), and where in it: 0 is the front. */
    lane?: string;
    position?: number;
  }) =>
    api.post<Environment>('/admin/environments', body),
  );

export function useLaneMutations() {
  return {
    create: useEnvironmentMutation((body: { name: string; color?: string }) => api.post<Lane>('/admin/environments/lanes', body)),
    update: useEnvironmentMutation(({ id, ...body }: { id: string; name?: string; color?: string; order?: number }) =>
      api.patch<Lane>(`/admin/environments/lanes/${id}`, body),
    ),
    remove: useEnvironmentMutation((id: string) => api.del(`/admin/environments/lanes/${id}`)),
  };
}

/** What putting a lane's stages in another order changes (ADR 0049): names, not ids. */
export interface Rerouting {
  stages: {
    id: string;
    name: string;
    before: string[];
    after: string[];
    /** What deploys there by itself, when that changes. */
    auto?: { before: string | null; after: string | null } | null;
  }[];
  /** Solutions whose own pipelines follow. */
  solutions?: string[];
  /** Set when another stage becomes the live one. */
  live: { before: string; after: string } | null;
}

export const previewStages = (lane: string, ids: string[]) =>
  api.get<Rerouting>(`/admin/environments/lanes/${lane}/stages/preview?${ids.map((id) => `stages=${id}`).join('&')}`);

export const useOrderStages = () =>
  useEnvironmentMutation(({ lane, ids }: { lane: string; ids: string[] }) => api.put(`/admin/environments/lanes/${lane}/stages`, { ids }));

/** The service lanes in another order; the main lane is always first. */
export function useOrderLanes() {
  const qc = useQueryClient();
  const { t } = useTranslation();
  return useMutation({
    mutationFn: (ids: string[]) => api.put('/admin/environments/lanes/order', { ids }),
    // Shown at once: a dragged lane is already where it was dropped.
    onMutate: (ids) =>
      qc.setQueryData<Environments>(['environments'], (data) =>
        data?.lanes && {
          ...data,
          lanes: [...data.lanes].sort((a, b) => ids.indexOf(a.id) - ids.indexOf(b.id)),
        },
      ),
    onError: (e) => toastApiError(e, t),
    onSettled: () => qc.invalidateQueries({ queryKey: ['environments'], exact: true }),
  });
}

/** What duplicating can copy besides configuration (ADR 0028). */
export interface CopyScope {
  scope: string;
  /** About people: offered with a warning. */
  personalData: boolean;
}

export const useCopyScopes = () =>
  useQuery({ queryKey: ['environments', 'copy-scopes'], queryFn: () => api.get<CopyScope[]>('/admin/environments/copy-scopes') });
export const useUpdateEnvironment = () =>
  useEnvironmentMutation(
    ({
      id,
      ...body
    }: {
      id: string;
      name?: string;
      order?: number;
      promotesFrom?: string[];
      mergesOwnChangesOnly?: boolean;
      deleteWhenMerged?: boolean;
      branchSources?: string;
      autoDeployFrom?: string;
      requiredApprovals?: number;
    }) =>
      api.patch<Environment>(`/admin/environments/${id}`, body),
  );
export const useDeleteEnvironment = () =>
  useEnvironmentMutation((id: string) => api.del(`/admin/environments/${id}`));

/** One configuration change of a migration, with how it lands in this environment when reviewed. */
export interface ConfigChange {
  id: string;
  kind: string;
  key: string;
  label: string;
  op: 'add' | 'update' | 'delete';
  /** The key the item had before this change renamed it; it stays the same item. */
  previousKey?: string | null;
  before: unknown;
  after: unknown;
  current?: unknown;
  outcome?: 'apply' | 'already' | 'merge' | 'conflict' | 'local' | null;
  /** What applying writes when the change merges into what this environment changed itself. */
  merged?: unknown;
  /** Where both sides changed the same thing differently; an empty path is the whole item. */
  conflicts?: MergeConflict[] | null;
  /** What the reviewer must decide before it applies here, e.g. records that still point at a row it takes away. */
  notice?: string | null;
}

export interface MergeConflict {
  path: string;
  ours: unknown;
  theirs: unknown;
}

export interface Migration {
  migrationId: string;
  name: string;
  description: string | null;
  origin: string;
  originName: string | null;
  /** Cut in the environment whose history this is: withdrawn there, not rolled back. */
  cutHere?: boolean;
  authorEmail: string | null;
  /** Its commit in the configuration repository; absent before git. */
  commit?: string | null;
  createdAt: string;
  appliedAt: string;
  rolledBackAt: string | null;
  resolutions: Record<string, string>;
  changes: ConfigChange[];
}

export interface Reviewed {
  migration: Migration;
  changes: ConfigChange[];
}

/**
 * Keyed `{migrationId}/{changeId}` for the whole change (overwrite or skip), or
 * `{migrationId}/{changeId}#{path}` for one conflicting path (ours or theirs): one item can change
 * in several pending migrations.
 */
export type Resolutions = Record<string, 'overwrite' | 'skip' | 'ours' | 'theirs' | 'clear-links'>;

/** Whether a reviewed change can go ahead with these choices. */
export function isResolved(migrationId: string, change: ConfigChange, resolutions: Resolutions): boolean {
  const whole = resolutions[`${migrationId}/${change.id}`];
  // A notice (records still point at a row it takes away) waits for the reviewer either way.
  if (change.notice && change.outcome !== 'already' && change.outcome !== 'local') return whole === 'clear-links' || whole === 'skip';
  if (change.outcome !== 'conflict') return true;
  if (whole) return true;
  const conflicts = change.conflicts ?? [];
  return (
    conflicts.length > 0 &&
    conflicts.every((c) => c.path !== '' && resolutions[`${migrationId}/${change.id}#${c.path}`])
  );
}

/**
 * The solution (ADR 0045) the deployment hooks below work on: its changes, history and pipeline.
 * Null is main, the environment's own configuration repository.
 */
export const SolutionScope = createContext<string | null>(null);

/** `path` for `solution`, or as it is for main. */
const on = (environment: string) => ({ headers: { 'X-Dcms-Environment': environment } });

const scoped = (path: string, solution: string | null) =>
  solution ? `${path}${path.includes('?') ? '&' : '?'}solution=${solution}` : path;

export const useUnpublished = (enabled: boolean) => {
  const solution = useContext(SolutionScope);
  return useQuery({
    queryKey: ['environments', 'changes', solution],
    enabled,
    queryFn: () => api.get<ConfigChange[]>(scoped('/admin/environments/changes', solution)),
  });
};

export const useHistory = () => {
  const solution = useContext(SolutionScope);
  return useQuery({
    queryKey: ['environments', 'migrations', solution],
    queryFn: () => api.get<Migration[]>(scoped('/admin/environments/migrations', solution)),
  });
};

/** What `from` has waiting to deploy here; shared by the list and the Incoming tab's count. */
/**
 * Where a deployment comes from: an environment of the pipeline, a configuration branch (ADR 0044
 * GC4.3), or a version of the solution (ADR 0045 part 2).
 */
export type DeploySource = { from: string } | { branch: string } | { version: string };

const sourceQuery = (source: DeploySource) =>
  'from' in source
    ? `from=${source.from}`
    : 'branch' in source
      ? `branch=${encodeURIComponent(source.branch)}`
      : `version=${encodeURIComponent(source.version)}`;

export const pendingQuery = (source: DeploySource | string, solution: string | null = null) => {
  const s = typeof source === 'string' ? { from: source } : source;
  return {
    queryKey: ['environments', 'pending', sourceQuery(s), solution],
    queryFn: () => api.get<Reviewed[]>(scoped(`/admin/environments/pending?${sourceQuery(s)}`, solution)),
  };
};

export const usePending = (source: DeploySource | string, enabled: boolean) =>
  useQuery({ ...pendingQuery(source, useContext(SolutionScope)), enabled });

export const useRollbackPlan = (migrationId: string | null) => {
  const solution = useContext(SolutionScope);
  return useQuery({
    queryKey: ['environments', 'rollback', migrationId, solution],
    enabled: !!migrationId,
    queryFn: () => api.get<Reviewed>(scoped(`/admin/environments/migrations/${migrationId}/rollback`, solution)),
  });
};

/** A commit of this environment's changes: a job (ADR 0045 part 2). */
export const useCutMigration = () => {
  const solution = useContext(SolutionScope);
  return useEnvironmentMutation((body: { name: string; description?: string; changes?: string[] }) =>
    api.post<{ jobId: string }>('/admin/environments/migrations', { ...body, solution: solution ?? undefined }),
  );
};

export const useApplyPending = () => {
  const solution = useContext(SolutionScope);
  return useEnvironmentMutation((body: DeploySource & { upTo: string; resolutions: Resolutions }) =>
    api.post<{ jobId: string }>('/admin/environments/pending/apply', { ...body, solution: solution ?? undefined }),
  );
};

/** Takes back the last migration cut here, before anyone deploys it: its changes are uncut again. */
export const useWithdraw = () => {
  const solution = useContext(SolutionScope);
  return useEnvironmentMutation((migrationId: string) =>
    api.post<{ jobId: string }>(scoped(`/admin/environments/migrations/${migrationId}/withdraw`, solution), {}),
  );
};

export const useRollback = () => {
  const solution = useContext(SolutionScope);
  return useEnvironmentMutation(({ migrationId, resolutions }: { migrationId: string; resolutions: Resolutions }) =>
    api.post<{ jobId: string }>(`/admin/environments/migrations/${migrationId}/rollback`, { resolutions, solution: solution ?? undefined }),
  );
};

/** A solution installed in an environment (ADR 0045): its branch there and its pipeline into it. */
export interface SolutionInstall {
  environmentId: string;
  branch: string | null;
  headCommit: string | null;
  promotesFrom: string[];
  requiredApprovals: number;
  branchSources: string | null;
  autoDeployFrom: string | null;
  version: string | null;
  managed: boolean;
}

/** A named set of configuration with its own repository; main (the workspace's id) holds what no other does. */
export interface Solution {
  id: string;
  uniqueName: string;
  displayName: string;
  description: string | null;
  repository: string | null;
  isMain: boolean;
  publisherId: string | null;
  /** Branch patterns whose pushes get a preview environment (main's are the workspace's). */
  previewBranches?: string | null;
  installedHere: boolean;
  installs: SolutionInstall[];
}

/** ADR 0045 S5: who makes solutions; its prefix starts the keys its solutions add. */
export interface Publisher {
  id: string;
  uniqueName: string;
  displayName: string;
  prefix: string;
}

export const usePublishers = (enabled = true) =>
  useQuery({ queryKey: ['environments', 'publishers'], enabled, queryFn: () => api.get<Publisher[]>('/admin/publishers') });

/**
 * The solution new items made here join (ADR 0045/0046): the preferred one when it is installed
 * here, else Main -- the same fallback the server makes.
 */
export function joinedBy(data: { preferred: string | null; solutions: Solution[] } | undefined): Solution | undefined {
  const list = data?.solutions ?? [];
  return list.find((s) => s.id === data?.preferred && (s.isMain || s.installedHere)) ?? list.find((s) => s.isMain);
}

/** The solution new keys here join, and the prefix they start with (its publisher's); null prefix when none. */
export function usePreferredPrefix(enabled = true): { solution: Solution | undefined; prefix: string | null } {
  const solutions = useSolutions(enabled);
  const preferred = joinedBy(solutions.data);
  const publishers = usePublishers(enabled && !!preferred?.publisherId);
  return { solution: preferred, prefix: publishers.data?.find((p) => p.id === preferred?.publisherId)?.prefix ?? null };
}

export function usePublisherMutations() {
  return {
    create: useEnvironmentMutation((body: { uniqueName: string; prefix: string; displayName?: string }) =>
      api.post<{ id: string }>('/admin/publishers', body),
    ),
    assign: useEnvironmentMutation(({ solution, publisherId }: { solution: string; publisherId: string | null }) =>
      api.put<void>(`/admin/solutions/${solution}/publisher`, { publisherId }),
    ),
  };
}

export interface SolutionItem {
  id: string;
  kind: string;
  key: string;
  label: string;
}

export const useSolutions = (enabled = true) =>
  useQuery({
    queryKey: ['environments', 'solutions'],
    enabled,
    queryFn: () => api.get<{ preferred: string | null; solutions: Solution[] }>('/admin/solutions'),
  });

/** Which solution owns what here (ADR 0046); an item not listed is main's. */
export interface SolutionOwners {
  preferred: string | null;
  items: { kind: string; key: string; itemId: string | null; solutionId: string }[];
}

export const useSolutionOwners = (enabled = true) =>
  useQuery({
    queryKey: ['environments', 'solutions', 'owners'],
    enabled,
    staleTime: 30_000,
    queryFn: () => api.get<SolutionOwners>('/admin/solutions/owners'),
  });

export const useSolutionItems = (solution: string | null) =>
  useQuery({
    queryKey: ['environments', 'solutions', solution, 'items'],
    enabled: !!solution,
    queryFn: () => api.get<SolutionItem[]>(`/admin/solutions/${solution}/items`),
  });

/** A variable a solution's items use, with what its makers say about it. */
export interface SolutionVariable {
  name: string;
  secret: boolean;
  /** False: explained, but no item uses it any more. */
  used: boolean;
  description: string | null;
  default: string | null;
}

export const useSolutionVariables = (solution: string | null) =>
  useQuery({
    queryKey: ['solutions', solution, 'variables'],
    enabled: !!solution,
    queryFn: () => api.get<SolutionVariable[]>(`/admin/solutions/${solution}/variables`),
  });

export function useSolutionMutations() {
  return {
    /** ADR 0048: what an environment holds itself (or the items named) as a new solution and its first version: a job. */
    exportEnvironment: useEnvironmentMutation((body: {
      uniqueName: string;
      displayName?: string;
      publisherId: string | null;
      environment: string;
      items?: string[];
      version: string;
    }) => api.post<{ jobId: string; id: string }>('/admin/solutions/export-environment', body)),
    update: useEnvironmentMutation(({ id, ...body }: {
      id: string;
      displayName?: string;
      description?: string;
      variables?: Record<string, { description: string | null; default: string | null }>;
      previewBranches?: string;
    }) =>
      api.patch<{ id: string }>(`/admin/solutions/${id}`, body),
    ),
    /** A job (part 2): a branch at what an environment holds, with a preview following it if asked. */
    startChange: useEnvironmentMutation(({ id, ...body }: { id: string; environment: string; branch: string; preview: boolean }) =>
      api.post<{ jobId: string }>(`/admin/solutions/${id}/changes`, body),
    ),
    remove: useEnvironmentMutation((id: string) => api.del<{ jobId: string }>(`/admin/solutions/${id}`)),
    /** A job (ADR 0045 part 2): the solution's id is known at once, its repository once the job ends. */
    create: useEnvironmentMutation((body: { uniqueName: string; displayName?: string; description?: string; publisherId?: string | null }) =>
      api.post<{ jobId: string; id: string }>('/admin/solutions', body),
    ),
    install: useEnvironmentMutation(({ id, environment }: { id: string; environment?: string }) =>
      api.post<{ jobId: string }>(`/admin/solutions/${id}/install`, { environment }),
    ),
    prefer: useEnvironmentMutation((solution: string | null) => api.put<void>('/admin/solutions/preferred', { solution })),
    /** Items (`kind/key`) moved into a solution: a job. */
    move: useEnvironmentMutation(({ solution, items }: { solution: string; items: string[] }) =>
      api.post<{ jobId: string }>(`/admin/solutions/${solution}/items`, { items }),
    ),
    /** One stage of a solution's pipeline: `environment` (by name) when not the current one. */
    pipeline: useEnvironmentMutation(
      ({ solution, environment, ...body }: {
        solution: string;
        environment?: string;
        promotesFrom?: string[];
        requiredApprovals?: number;
        autoDeployFrom?: string;
        branchSources?: string;
      }) => api.patch<SolutionInstall>(`/admin/solutions/${solution}/pipeline`, body, environment ? on(environment) : undefined),
    ),
  };
}

/** ADR 0045 S4: what importing a package would do. */
export interface ImportPlan {
  manifest: {
    id: string;
    uniqueName: string;
    displayName: string;
    version: string;
    requires: { plugins: string[] };
    publisher?: { uniqueName: string; displayName: string; prefix: string } | null;
  };
  solutionId: string | null;
  installed: string | null;
  items: PackageItem[];
  removed: PackageItem[];
  blockers: { key: string; detail: string | null }[];
  variables: { name: string; secret: boolean; description?: string | null; default?: string | null }[];
  linkReferences: string[];
  /** The catalogue's version of each required solution the workspace lacks. */
  offers: { uniqueName: string; version: string }[];
  /** Media files its content names that the library lacks: added by the import. */
  mediaFiles?: number;
  mediaBytes?: number;
  /** What does not stop it but should be known first. */
  warnings?: { key: string; detail: string | null }[];
}

export interface PackageItem {
  kind: string;
  key: string;
  label: string | null;
  action: 'add' | 'update' | 'unchanged' | 'takeOver' | 'blocked' | 'remove';
  /** What the environment holds under this key now, and what the package brings, where there is something to weigh. */
  current?: unknown;
  value?: unknown;
  /** It may go in under another key, clearing a clash. */
  renamable?: boolean;
  renamedFrom?: string | null;
  /** ADR 0048: what a person picks before the import goes ahead; absent when there is nothing to decide. */
  choices?: Decision[] | null;
  /** Changed here since it was last committed. */
  localEdit?: boolean;
  /** An app's settings that do not fit this platform's plugin: each needs a value (JSON pointer into its settings). */
  settings?: { pointer: string; message: string }[] | null;
}

/** take: the package's; keep: what is here; skip: leave it out; rename: in under another key. */
export type Decision = 'take' | 'keep' | 'skip' | 'rename';

export interface ImportChoices {
  managed: boolean;
  variables: Record<string, string>;
  linkReferences: Record<string, string>;
  confirmRemovals: boolean;
  /** `kind/key` to the key it goes in under. */
  renames?: Record<string, string>;
  /** For each item the plan asks about (kind/key): take, keep or skip. */
  decisions?: Record<string, string>;
  /** For an app (plugins/key): values for the settings the plan names, by JSON pointer. */
  settings?: Record<string, Record<string, string>>;
}

/** Where a package comes from: an upload of this workspace's, or a version in the platform's catalogue. */
export interface PackageSource {
  uploadId?: string;
  catalogName?: string;
  catalogVersion?: string;
}

/** ADR 0045 part 2: a version of a solution, tagged in its repository, its package kept. */
export interface SolutionVersion {
  version: string;
  commit: string;
  notes: string | null;
  source: 'made' | 'imported' | 'catalogue';
  madeIn: string | null;
  package: boolean;
  size: number | null;
  sha256: string | null;
  createdBy: string | null;
  createdAt: string;
  installedIn: string[];
}

export const useSolutionVersions = (solution: string | null) =>
  useQuery({
    queryKey: ['solutions', solution, 'versions'],
    enabled: !!solution,
    queryFn: () => api.get<SolutionVersion[]>(`/admin/solutions/${solution}/versions`),
  });

/** What changed from version `from` to `to`, item by item. */
export const useVersionDiff = (solution: string, from: string, to: string) =>
  useQuery({
    queryKey: ['solutions', solution, 'compare', from, to],
    queryFn: () => api.get<ConfigChange[]>(`/admin/solutions/${solution}/compare?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}`),
    staleTime: Infinity,
  });

/** What one commit of a solution's repository (main's: the workspace's id) changed. */
export const useCommitChanges = (solution: string, sha: string | null) =>
  useQuery({
    queryKey: ['solutions', solution, 'commit', sha],
    enabled: !!sha,
    queryFn: () => api.get<ConfigChange[]>(`/admin/solutions/${solution}/commits/${sha}`),
    staleTime: Infinity,
  });

/** Saves a version's package to the user's disk. */
export async function downloadVersion(solution: { id: string; uniqueName: string }, version: string) {
  const blob = await api.downloadBlob(`/admin/solutions/${solution.id}/versions/${version}/package`);
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = `${solution.uniqueName}-${version}.dcms.zip`;
  a.click();
  URL.revokeObjectURL(a.href);
}

export function usePackageMutations() {
  return {
    /** Makes a version from an environment's head (this one when none is named): a job. */
    makeVersion: useMutation({
      mutationFn: ({ solution, ...body }: { solution: string; version: string; notes?: string; environment?: string }) =>
        api.post<{ jobId: string }>(`/admin/solutions/${solution}/versions`, body),
    }),
    /** Keeps a package file a day, for planning and importing it. */
    upload: useMutation({
      mutationFn: (file: File) => {
        const form = new FormData();
        form.append('file', file);
        return api.upload<{ uploadId: string; size: number; expiresAt: string }>('/admin/solutions/uploads', form);
      },
    }),
    plan: useMutation({
      mutationFn: (body: { source: PackageSource; environment: string; choices?: Pick<ImportChoices, 'renames' | 'settings'> }) =>
        api.post<ImportPlan>('/admin/solutions/import/plan', body),
    }),
    importPackage: useEnvironmentMutation((body: { source: PackageSource; environment: string; choices: ImportChoices }) =>
      api.post<{ jobId: string }>('/admin/solutions/import', body),
    ),
    uninstall: useEnvironmentMutation(({ solution, environment }: { solution: string; environment: string }) =>
      api.post<{ jobId: string }>(`/admin/solutions/${solution}/uninstall`, { environment, confirmRemovals: true }),
    ),
  };
}

/** ADR 0045 S6: the platform's catalogue, each solution's newest version and the one installed here. */
export interface CatalogOffer {
  latest: { id: string; uniqueName: string; displayName: string; version: string; publisher: string | null; notes?: string | null };
  versions: string[];
  installed: string | null;
}

export const useCatalog = (enabled = true) =>
  useQuery({ queryKey: ['environments', 'catalog'], enabled, queryFn: () => api.get<CatalogOffer[]>('/admin/solutions/catalog') });

export const uninstallPlan = (solution: string, environment: string) =>
  api.get<{ removed: PackageItem[]; blockers: { key: string; detail: string | null }[] }>(
    `/admin/solutions/${solution}/uninstall?environment=${environment}`,
  );

export type Ownership = 'Mixed' | 'Local' | 'Managed';

export interface Policy {
  kind: string;
  itemKey: string | null;
  mode: Ownership;
}

/** The kinds of configuration that move between environments, in the order a deployment applies them. */
export const CONFIG_KINDS = ['roles', 'plugins', 'api-connections', 'sites', 'user-auth', 'dynamic-apps', 'functions'] as const;

/** Every kind a policy can name: configuration, and published content (ADR 0028), which a deployment carries only when ticked. */
export const POLICY_KINDS = [...CONFIG_KINDS, 'links', 'content'] as const;

/** How locked an environment is, in one word for its tile: none, some kinds, or everything. */
export function lockState(policies: Policy[] | undefined): 'open' | 'partial' | 'locked' {
  const managed = POLICY_KINDS.filter((k) => policies?.find((p) => p.kind === k && p.itemKey == null)?.mode === 'Managed').length;
  return managed === 0 ? 'open' : managed >= CONFIG_KINDS.length ? 'locked' : 'partial';
}

export const usePolicies = (environmentId: string | undefined) =>
  useQuery({
    queryKey: ['environments', 'policies', environmentId],
    enabled: !!environmentId,
    queryFn: () => api.get<Policy[]>(`/admin/environments/${environmentId}/policies`),
  });

/**
 * Whether this environment leaves an item of `kind` to deployments (ADR 0028): its own policy
 * when it has one, the kind's otherwise. `canCreate` holds while some new item could still be
 * made here -- the kind is not managed, or an item exception keeps one name local.
 */
export function useManaged(kind: string) {
  const environments = useEnvironments();
  const current = getCurrentEnvironment() ?? 'production';
  const here = environments.data?.enabled ? environments.data.environments.find((e) => e.name === current) : undefined;
  const policies = usePolicies(here?.id);
  const list = here ? (policies.data ?? []) : [];
  const kindManaged = list.find((p) => p.kind === kind && p.itemKey == null)?.mode === 'Managed';
  const managed = (itemKey?: string | null) => {
    const own = itemKey ? list.find((p) => p.kind === kind && p.itemKey === itemKey) : undefined;
    return own ? own.mode === 'Managed' : kindManaged;
  };
  // A new site has no key until it exists, so no exception can let one be made (the server agrees).
  const canCreate =
    !kindManaged || (kind !== 'sites' && list.some((p) => p.kind === kind && p.itemKey != null && p.mode !== 'Managed'));
  return { here, managed, canCreate };
}

export function useSavePolicies(environmentId: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (policies: Policy[]) => api.put(`/admin/environments/${environmentId}/policies`, policies),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['environments', 'policies', environmentId] }),
  });
}

export interface EnvironmentLink {
  id: string;
  kind: 'app' | 'users' | 'contracts' | 'tables';
  targetEnvironmentId: string;
  targetKey: string | null;
  access: 'Read' | 'ReadWrite';
  /** What a contracts link may call (`contract/Operation`) or a tables link may do (`table:verb`). */
  grants: string[];
}

/** ADR 0045: the link references bound in an environment, `{name: environment id}`. */
export function useLinkReferences(environmentId: string) {
  const qc = useQueryClient();
  const key = ['environments', 'link-references', environmentId];
  return {
    query: useQuery({ queryKey: key, queryFn: () => api.get<Record<string, string>>(`/admin/environments/${environmentId}/link-references`) }),
    save: useMutation({
      mutationFn: (references: Record<string, string>) => api.put<Record<string, string>>(`/admin/environments/${environmentId}/link-references`, references),
      onSuccess: () => void qc.invalidateQueries({ queryKey: key }),
    }),
  };
}

export const useLinks = (environmentId: string) =>
  useQuery({
    queryKey: ['environments', 'links', environmentId],
    queryFn: () => api.get<EnvironmentLink[]>(`/admin/environments/${environmentId}/links`),
  });

/**
 * An enabled app of an environment and what a link to it may use: its address (app links),
 * operations (contracts links) and tables (tables links).
 */
export interface OfferedApp {
  slug: string;
  name: string;
  pluginId: string;
  operations: { grant: string; risk: 'read' | 'safe' | 'dangerous'; description: string | null }[];
  tables: string[];
}

export const useOffers = (environmentId: string) =>
  useQuery({
    queryKey: ['environments', 'offers', environmentId],
    queryFn: () => api.get<OfferedApp[]>(`/admin/environments/${environmentId}/offers`),
    enabled: !!environmentId,
  });

export function useLinkMutations(environmentId: string) {
  const qc = useQueryClient();
  const onSuccess = () => void qc.invalidateQueries({ queryKey: ['environments', 'links', environmentId] });
  return {
    add: useMutation({
      mutationFn: (
        body:
          | { kind: 'app'; targetEnvironmentId: string; targetKey: string; access: 'read' | 'readWrite' }
          | { kind: 'users'; targetEnvironmentId: string }
          | { kind: 'contracts' | 'tables'; targetEnvironmentId: string; targetKey: string; grants: string[] },
      ) => api.post(`/admin/environments/${environmentId}/links`, body),
      onSuccess,
    }),
    remove: useMutation({
      mutationFn: (linkId: string) => api.del(`/admin/environments/${environmentId}/links/${linkId}`),
      onSuccess,
    }),
  };
}

/** An environment's own value for `${{ vars.NAME }}` (ADR 0044); a secret's value is never sent back. */
export interface EnvironmentVariable {
  name: string;
  value: string | null;
  secret: boolean;
  updatedAt: string;
}

/** A setting of an item that comes from a variable: `path` is a JSON pointer, or `$secrets/NAME`. */
export interface VariableUse {
  kind: string;
  key: string;
  path: string;
  expression: string;
}

/** An item as deployments see it, its variables as expressions. */
export interface ConfigItem {
  kind: string;
  key: string;
  label: string;
  value: unknown;
}

export const useVariables = (environmentId: string) =>
  useQuery({
    queryKey: ['environments', 'variables', environmentId],
    queryFn: () => api.get<{ variables: EnvironmentVariable[]; uses: VariableUse[] }>(`/admin/environments/${environmentId}/variables`),
  });

export const useConfigItems = (environmentId: string, enabled: boolean) =>
  useQuery({
    queryKey: ['environments', 'items', environmentId],
    queryFn: () => api.get<ConfigItem[]>(`/admin/environments/${environmentId}/items`),
    enabled,
  });

export function useVariableMutations(environmentId: string) {
  const qc = useQueryClient();
  const onSuccess = () => {
    void qc.invalidateQueries({ queryKey: ['environments', 'variables', environmentId] });
    void qc.invalidateQueries({ queryKey: ['environments', 'items', environmentId] });
  };
  const base = `/admin/environments/${environmentId}`;
  return {
    set: useMutation({
      mutationFn: ({ name, value, secret }: { name: string; value: string; secret: boolean }) =>
        api.put(`${base}/variables/${encodeURIComponent(name)}`, { value, secret }),
      onSuccess,
    }),
    remove: useMutation({
      mutationFn: (name: string) => api.del(`${base}/variables/${encodeURIComponent(name)}`),
      onSuccess,
    }),
    bind: useMutation({
      mutationFn: (use: VariableUse) => api.post(`${base}/bindings`, use),
      onSuccess,
    }),
    unbind: useMutation({
      mutationFn: ({ kind, key, path }: Pick<VariableUse, 'kind' | 'key' | 'path'>) =>
        api.del(`${base}/bindings?${new URLSearchParams({ kind, key, path })}`),
      onSuccess,
    }),
  };
}

/** Every text setting of a value, as JSON pointers: what a variable can stand in for. */
export function textPaths(value: unknown, path = ''): string[] {
  if (typeof value === 'string') return [path];
  if (Array.isArray(value)) return value.flatMap((v, i) => textPaths(v, `${path}/${i}`));
  if (value && typeof value === 'object') {
    return Object.entries(value).flatMap(([k, v]) =>
      path === '' && k === '$secrets' ? [] : textPaths(v, `${path}/${k.replace(/~/g, '~0').replace(/\//g, '~1')}`),
    );
  }
  return [];
}

/** A site's or app's code before configuration is committed or deployed (ADR 0044 GC3.7). */
export interface CodeStatus {
  kind: string;
  key: string;
  name: string;
  id: string;
  live: string | null;
  built: string | null;
  /** Its live commit is not built (a site) or not deployed (an app) yet. */
  unbuilt: boolean;
  /** Branches someone has IDE edits on that are not committed. */
  drafts: string[];
}

/** What of an environment's code is not committed or not built; `of` another environment of the workspace. */
export const fetchCodeStatus = (of?: string) =>
  api.get<CodeStatus[]>(`/admin/environments/code-status${of ? `?of=${encodeURIComponent(of)}` : ''}`);

/** The sites and apps a commit or deployment would leave code behind for. */
export const codeLeftBehind = (status: CodeStatus[]) => status.filter((s) => s.drafts.length > 0 || s.unbuilt);

// ---------- git (ADR 0044 GC4/GC5) ----------

export interface ConfigBranch {
  name: string;
  head: string;
  environment: string | null;
  check: string | null;
  deploysHere: boolean;
  autoDeploys: boolean;
  /** The environment previewing this branch, when it has one (part 2). */
  preview?: string | null;
}
export interface DeployRequest {
  number: number;
  title: string | null;
  url: string | null;
  from: string | null;
  head: string | null;
  approvals: number;
  required: number;
}
export interface GitSettings {
  convertedAt: string | null;
  repository: string | null;
  previewBranches: string | null;
  contentInGit: string | null;
  cloneUrl: string | null;
  sshUrl: string | null;
  /** ADR 0048: each service line's own repository (absent from older servers). */
  lanes?: { id: string; name: string; main: boolean; repository: string | null; cloneUrl: string | null }[];
}
export interface Mirror {
  name: string;
  address: string | null;
  lastUpdate: string | null;
  lastError: string | null;
  interval: string | null;
}

/** These routes act on the environment the header names: the one on the page, not the switcher's. */

/** The configuration branches of the scoped solution's repository (main's when none), as `environment` sees them. */
export function useConfigBranches(environment: string) {
  const solution = useContext(SolutionScope);
  return useQuery({
    queryKey: ['environments', 'git', 'branches', environment, solution],
    queryFn: () => api.get<ConfigBranch[]>(scoped('/admin/environments/branches', solution), on(environment)),
  });
}

export function useDeployRequests(environment: string) {
  const solution = useContext(SolutionScope);
  return useQuery({
    queryKey: ['environments', 'git', 'requests', environment, solution],
    queryFn: () => api.get<DeployRequest[]>(scoped('/admin/environments/deploy-requests', solution), on(environment)),
  });
}

export function useDeployRequestMutations(environment: string) {
  const qc = useQueryClient();
  const solution = useContext(SolutionScope);
  const onSuccess = () => void qc.invalidateQueries({ queryKey: ['environments', 'git'] });
  return {
    request: useMutation({
      mutationFn: (branch: string) =>
        api.post<{ number: number; url: string | null }>(
          '/admin/environments/deploy-requests', { branch, solution: solution ?? undefined }, on(environment),
        ),
      onSuccess,
    }),
    approve: useMutation({
      mutationFn: (number: number) =>
        api.post(scoped(`/admin/environments/deploy-requests/${number}/approve`, solution), undefined, on(environment)),
      onSuccess,
    }),
  };
}

export function useGitSettings() {
  return useQuery({
    queryKey: ['environments', 'git', 'settings'],
    queryFn: () => api.get<GitSettings>('/admin/environments/git/convert'),
  });
}

export function useGitSettingMutations() {
  const qc = useQueryClient();
  const onSuccess = () => void qc.invalidateQueries({ queryKey: ['environments', 'git'] });
  return {
    previews: useMutation({
      mutationFn: (patterns: string) => api.put('/admin/environments/git/preview-branches', { patterns }),
      onSuccess,
    }),
    content: useMutation({
      mutationFn: (patterns: string) =>
        api.put<{ types: { type: string; count: number }[]; warnings: string[] }>('/admin/environments/git/content', { patterns }),
      onSuccess,
    }),
  };
}

export function useMirrors() {
  return useQuery({ queryKey: ['environments', 'git', 'mirrors'], queryFn: () => api.get<Mirror[]>('/admin/config/mirrors') });
}

export function useMirrorMutations() {
  const qc = useQueryClient();
  const onSuccess = () => void qc.invalidateQueries({ queryKey: ['environments', 'git', 'mirrors'] });
  return {
    add: useMutation({
      mutationFn: (m: { address: string; username: string; token: string }) => api.post('/admin/config/mirrors', m),
      onSuccess,
    }),
    remove: useMutation({ mutationFn: (name: string) => api.del(`/admin/config/mirrors/${encodeURIComponent(name)}`), onSuccess }),
  };
}
