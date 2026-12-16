import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type { UsageSnapshot } from '@dcms/ui';
import { platformApi } from '../../lib/api';

export interface TenantRow {
  tenantId: string;
  slug: string;
  name: string | null;
  status: string;
  createdAt: string | null;
  members: number;
  domains: number;
  verifiedDomains: number;
  sites: number;
  contentItems: number;
  publishedItems: number;
  mediaAssets: number;
  enabledPlugins: number;
  visitorAccounts: number;
  formSubmissions: number;
  storageBytes: number;
  /** The cap storageBytes is held to; uploads are refused once it is reached. */
  quotaBytes: number;
  /** Everything the tenant stores, from its latest usage snapshot; 0 before the first one. */
  usageBytes: number;
  /** The tenant's own id (ADR 0028), and `environment` its environments besides production, comma-separated; null with production alone. */
  workspaceId: string | null;
  environment: string | null;
  /** Deleted (ADR 0043): suspended since, and restorable until `purgeAt`. */
  deletionScheduledAt: string | null;
  purgeAt: string | null;
}

/** One tenant for its page: the directory row, the media split and the usage snapshot. */
export interface TenantDetail {
  tenant: TenantRow;
  originalBytes: number;
  variantBytes: number;
  /** Null until the tenant has been measured once. */
  usage: UsageSnapshot | null;
}

/** Who and what a tenant has. From admin-api, because the obs views carry no email address. */
export interface TenantDirectory {
  domains: { hostname: string; verified: boolean; primary: boolean; createdAt: string }[];
  members: { userId: string; email: string; createdAt: string; roles: string[] }[];
  plugins: { id: string; pluginId: string; name: string; slug: string; enabled: boolean; createdAt: string }[];
}

export function useTenants(search: string) {
  return useQuery({
    queryKey: ['platform-tenants', search],
    queryFn: () =>
      platformApi.get<TenantRow[]>(
        `/tenants${search ? `?search=${encodeURIComponent(search)}` : ''}`,
      ),
  });
}

/** Under `platform-tenants`, so the live `tenants` tag and every tenant mutation refresh it too. */
export function useTenant(tenantId: string) {
  return useQuery({
    queryKey: ['platform-tenants', 'detail', tenantId],
    queryFn: () => platformApi.get<TenantDetail>(`/tenants/${tenantId}`),
  });
}

/**
 * Domains, apps and member roles belong to one environment (ADR 0028): the directory of the one
 * named, production when none. Members themselves are the workspace's.
 */
export function useTenantDirectory(tenantId: string, environmentId?: string) {
  return useQuery({
    queryKey: ['platform-tenants', 'directory', tenantId, environmentId ?? 'production'],
    queryFn: () =>
      platformApi.get<TenantDirectory>(
        `/tenants/${tenantId}/directory${environmentId ? `?environment=${environmentId}` : ''}`,
      ),
  });
}

/** One of a workspace's environments (ADR 0028), with what it holds. Production's id is the tenant's. */
export interface TenantEnvironment {
  id: string;
  name: string;
  order: number;
  purpose: 'stage' | 'feature' | 'service';
  /** Its lane (ADR 0046): the main lane's id is the tenant's. */
  laneId?: string;
  /** Its lane's name and colour token (ADR 0046). */
  lane?: { name: string; color: string } | null;
  isProduction: boolean;
  /** False while its copy is being made: nothing there can be opened yet. */
  ready: boolean;
  forkedFrom: string | null;
  promotesFrom: string[];
  createdAt: string;
  sites: number;
  domains: number;
  apps: number;
  liveFunctionApps: number;
}

export function useTenantEnvironments(tenantId: string) {
  return useQuery({
    queryKey: ['platform-tenants', 'environments', tenantId],
    queryFn: () => platformApi.get<TenantEnvironment[]>(`/tenants/${tenantId}/environments`),
  });
}

/** Measures the tenant now (admin-api, at most every two minutes); the page then re-reads obs. */
export function useRecalculateUsage(tenantId: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: () => platformApi.post<unknown>(`/tenants/${tenantId}/usage/recalculate`),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['platform-tenants'] }),
  });
}

/**
 * Suspend and resume are performed by admin-api, which owns the tenancy schema (ADR 0003) and
 * the two enforcement points that make the status mean anything. platform-api checks the
 * operator against platform:tenants:lifecycle and forwards, naming them in the propagated
 * actor headers so the audit record says who asked rather than which service relayed it.
 */
export function useSetTenantStatus() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ tenantId, suspend }: { tenantId: string; suspend: boolean }) =>
      platformApi.post<void>(`/tenants/${tenantId}/${suspend ? 'suspend' : 'resume'}`),
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: ['platform-tenants'] });
      void qc.invalidateQueries({ queryKey: ['platform-overview'] });
    },
  });
}

function useTenantMutation<TVars, TResult = void>(fn: (vars: TVars) => Promise<TResult>) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: ['platform-tenants'] });
      void qc.invalidateQueries({ queryKey: ['platform-overview'] });
    },
  });
}

export interface CreatedTenant {
  tenantId: string;
  slug: string;
  name: string;
  ownerEmail: string;
  /** Mailed to the owner too; shown so it can be passed on by hand. */
  invitationLink: string;
  invitationExpiresAt: string;
}

/** A workspace with no members yet: its owner is invited and becomes the owner by accepting (ADR 0043). */
export const useCreateTenant = () =>
  useTenantMutation((body: { slug: string; name: string; ownerEmail: string; solutions?: CatalogPick[] }) =>
    platformApi.post<CreatedTenant>('/tenants', body),
  );

/** ADR 0045 S6: a version of a solution in the platform's catalogue. */
export interface CatalogEntry {
  id: string;
  uniqueName: string;
  displayName: string;
  version: string;
  publisher: string | null;
  publishedAt: string;
  /** The version's release notes, from its package (part 2). */
  notes?: string | null;
}

/** A version a workspace keeps of one of its solutions, which the catalogue can publish as it is. */
export interface WorkspaceVersion {
  solutionId: string;
  uniqueName: string;
  displayName: string;
  version: string;
  notes: string | null;
  source: 'made' | 'imported' | 'catalogue';
  createdAt: string;
}

export const useWorkspaceVersions = (tenantId: string | null) =>
  useQuery({
    queryKey: ['platform-solutions', 'workspace', tenantId],
    enabled: !!tenantId,
    queryFn: () => platformApi.get<WorkspaceVersion[]>(`/solutions/workspaces/${tenantId}`),
  });

export interface CatalogPick {
  name: string;
  version: string;
}

export const useCatalog = (enabled = true) =>
  useQuery({ queryKey: ['platform-solutions'], enabled, queryFn: () => platformApi.get<CatalogEntry[]>('/solutions') });

export function useCatalogMutations() {
  const qc = useQueryClient();
  const done = () => void qc.invalidateQueries({ queryKey: ['platform-solutions'] });
  return {
    publish: useMutation({
      mutationFn: (file: File) => {
        const form = new FormData();
        form.append('file', file);
        return platformApi.upload<CatalogEntry>('/solutions', form);
      },
      onSuccess: done,
    }),
    /** A workspace's kept version, published as it is: a job. */
    fromWorkspace: useMutation({
      mutationFn: (body: { tenantId: string; solution: string; version: string }) =>
        platformApi.post<{ jobId: string }>('/solutions/from-workspace', body),
    }),
    withdraw: useMutation({
      mutationFn: (e: CatalogEntry) =>
        platformApi.del<void>(`/solutions?name=${encodeURIComponent(e.uniqueName)}&version=${encodeURIComponent(e.version)}`),
      onSuccess: done,
    }),
  };
}

export const useRenameTenant = (tenantId: string) =>
  useTenantMutation((name: string) => platformApi.patch<{ name: string }>(`/tenants/${tenantId}`, { name }));

/** To a member: they become the only owner. */
export const useTransferTenant = (tenantId: string) =>
  useTenantMutation((userId: string) => platformApi.post<{ ownerEmail: string }>(`/tenants/${tenantId}/transfer`, { userId }));

/** Suspended now, purged once the platform's grace period has passed. */
export const useDeleteTenant = (tenantId: string) =>
  useTenantMutation(() => platformApi.post<{ purgeAt: string }>(`/tenants/${tenantId}/schedule-deletion`));

/** Calls the deletion off; the workspace stays suspended until resumed. */
export const useRestoreTenant = (tenantId: string) =>
  useTenantMutation(() => platformApi.post<void>(`/tenants/${tenantId}/restore`));

/** The tenant's storage cap. Performed by admin-api, checked here against platform:tenants:write. */
export function useSetStorageQuota() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ tenantId, quotaBytes }: { tenantId: string; quotaBytes: number }) =>
      platformApi.put<void>(`/tenants/${tenantId}/storage-quota`, { quotaBytes }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['platform-tenants'] }),
  });
}

/** A tenant's AI agent policy as admin-api stores it: null turns and absent prompts are the defaults. */
export interface AgentPolicy {
  maxTurns: number | null;
  defaultMaxTurns: number;
  maxMaxTurns: number;
  assistantMaxTurns: number | null;
  defaultAssistantMaxTurns: number;
  maxAssistantMaxTurns: number;
  compactAtTokens: number | null;
  defaultCompactAtTokens: number;
  minCompactAtTokens: number;
  maxCompactAtTokens: number;
  prompts: Record<string, string>;
  /** Prompts built on the server (the site chatbot's), which @dcms/core does not carry. */
  serverPrompts: { key: string; title: string; usedFor: string; placeholders: string[]; text: string }[];
}

/** What the console saves: null limits are the defaults, absent prompts the shipped ones. */
export interface AgentPolicyUpdate {
  maxTurns: number | null;
  assistantMaxTurns: number | null;
  compactAtTokens: number | null;
  prompts: Record<string, string>;
}

export function useAgentPolicy(tenantId: string) {
  return useQuery({
    queryKey: ['platform-tenants', 'ai-agent-policy', tenantId],
    queryFn: () => platformApi.get<AgentPolicy>(`/tenants/${tenantId}/ai-agent-policy`),
  });
}

/** The whole policy at once. Performed by admin-api, checked here against platform:tenants:write. */
export function useSetAgentPolicy(tenantId: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (policy: AgentPolicyUpdate) =>
      platformApi.put<void>(`/tenants/${tenantId}/ai-agent-policy`, policy),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['platform-tenants', 'ai-agent-policy', tenantId] }),
  });
}

/** Why a domain serves nothing; the delivery plane's own conditions, in its order. */
export type NotServing = 'unverified' | 'unlinked' | 'site-deleted' | 'unpublished' | 'suspended';

/** One of a tenant's domains as the console sees it (#696). */
export interface TenantDomain {
  id: string;
  hostname: string;
  environment: { id: string; name: string };
  /** `provided`: an address under the platform's zone, made and verified for the tenant. */
  kind: 'provided' | 'custom';
  primary: boolean;
  /** The publishing branch it serves; null for release. */
  branch: string | null;
  createdAt: string;
  verifiedAt: string | null;
  /** The record the tenant still has to publish; null once verified. */
  txt: { name: string; value: string } | null;
  /** Null when not linked; `name` null when the site was deleted. */
  site: { id: string; name: string | null } | null;
  notServing: NotServing | null;
  certificate: {
    /** `own`: issued for it; `wildcard`: a platform certificate covers it; `none`: neither yet. */
    state: 'own' | 'wildcard' | 'none';
    coveredBy: string | null;
    source: string | null;
    issuer: string | null;
    notAfter: string | null;
    lastError: string | null;
    failures: number;
    reissueRequested: boolean;
  };
}

/** What DNS answered just now; nothing of it is stored. */
export interface DnsCheck {
  checkedAt: string;
  error?: string;
  txt?: { name: string; expected: string; found: string[]; matches: boolean };
  cnames?: string[];
  addresses?: string[];
  platformAddresses?: string[];
  pointsHere?: boolean;
}

/** The domains of one environment, or of every one when none is named. */
export function useTenantDomains(tenantId: string, environmentId?: string) {
  return useQuery({
    queryKey: ['platform-tenants', 'domains', tenantId, environmentId ?? 'all'],
    queryFn: () =>
      platformApi.get<TenantDomain[]>(
        `/tenants/${tenantId}/domains${environmentId ? `?environment=${environmentId}` : ''}`,
      ),
  });
}

export function useDnsCheck(tenantId: string) {
  return useMutation({
    mutationFn: (domainId: string) => platformApi.post<DnsCheck>(`/tenants/${tenantId}/domains/${domainId}/dns-check`),
  });
}

/** Asks the edge for a fresh certificate. Checked here against platform:certificates:manage. */
export function useReissueCertificate(tenantId: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (domainId: string) => platformApi.post<void>(`/tenants/${tenantId}/domains/${domainId}/certificate/reissue`),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['platform-tenants', 'domains', tenantId] }),
  });
}

/** One per-tenant limit (ADR 0042): the platform default, the tenant's override, and use where exact. */
export interface TenantLimit {
  key: string;
  group: string;
  title: string;
  description: string;
  unit: string;
  /** Null: no limit unless one is set. */
  default: number | null;
  min: number;
  max: number;
  /** The override; null is the default. */
  value: number | null;
  used: number | null;
}

export function useTenantLimits(tenantId: string) {
  return useQuery({
    queryKey: ['platform-tenants', 'limits', tenantId],
    queryFn: () => platformApi.get<TenantLimit[]>(`/tenants/${tenantId}/limits`),
  });
}

/** The whole set of overrides; null resets one to the default. Checked here against platform:tenants:write. */
export function useSetTenantLimits(tenantId: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (overrides: Record<string, number | null>) => platformApi.put<void>(`/tenants/${tenantId}/limits`, { overrides }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['platform-tenants', 'limits', tenantId] }),
  });
}

/** What a workspace may use (ADR 0043): the platform's default, and this workspace's override. */
export interface TenantFeature {
  key: string;
  title: string;
  description: string;
  kind: 'bool' | 'list';
  /** For a list: every value it can hold. */
  choices: { value: string; label: string }[] | null;
  default: boolean | string[];
  /** Null: the platform's default. */
  value: boolean | string[] | null;
}

export function useTenantFeatures(tenantId: string) {
  return useQuery({
    queryKey: ['platform-tenants', 'features', tenantId],
    queryFn: () => platformApi.get<TenantFeature[]>(`/tenants/${tenantId}/features`),
  });
}

/** The whole set of overrides; a feature left out follows the platform. Apps switch at once. */
export function useSetTenantFeatures(tenantId: string) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (overrides: Record<string, boolean | string[]>) =>
      platformApi.put<{ appsSwitchedOff: number; appsSwitchedOn: number }>(`/tenants/${tenantId}/features`, { overrides }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['platform-tenants', 'features', tenantId] }),
  });
}
