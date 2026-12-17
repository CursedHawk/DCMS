import { useQuery } from '@tanstack/react-query';
import { csrfHeader } from '@dcms/core';
import { runtimeConfig } from './runtime-config';

const adminApiBase = runtimeConfig.adminApiBase;
const STORAGE_KEY = 'dcms.tenant';

export interface TenantSummary {
  tenantId: string;
  slug: string;
  name: string;
}

/** Switches tenant with a full load, because permissions and almost every query are tenant-scoped. */
export function switchTenant(slug: string): void {
  setCurrentTenantSlug(slug);
  window.location.assign('/');
}

const environmentKey = (slug: string) => `dcms.environment:${slug}`;

/**
 * The environment selected in the current tenant (ADR 0028); null is production. Each tab keeps
 * its own (sessionStorage), so two tabs can work in two environments; a new tab starts in the one
 * chosen last (localStorage), then keeps it.
 */
export function getCurrentEnvironment(): string | null {
  const slug = getCurrentTenantSlug();
  if (!slug) return null;
  const key = environmentKey(slug);
  let own = sessionStorage.getItem(key);
  if (own === null) {
    own = localStorage.getItem(key) ?? '';
    sessionStorage.setItem(key, own);
  }
  return own || null;
}

/** This tab's environment, and the one a new tab starts in; '' or production is production. */
function rememberEnvironment(slug: string, name: string | null): void {
  const value = name && name !== 'production' ? name : '';
  sessionStorage.setItem(environmentKey(slug), value);
  if (value) localStorage.setItem(environmentKey(slug), value);
  else localStorage.removeItem(environmentKey(slug));
}

/**
 * `to` as a path of this console, or null when it leads anywhere else (`//host`, `/\\host`,
 * `https:`…): a notification's link can come from a plugin or a tenant function.
 */
export function sameOriginPath(to: string, origin: string): string | null {
  try {
    const url = new URL(to, origin);
    return url.origin === origin ? url.pathname + url.search : null;
  } catch {
    return null;
  }
}

/**
 * Switches environment with a full load, keeping the path up to its first id
 * (`/sites/<id>/settings` lands on `/sites`, `/settings/roles` stays): the same screens exist
 * there, but an id names a row of this environment. `to` lands on a path of the new environment
 * instead, such as a notification's link, whose ids are that environment's.
 */
export function switchEnvironment(name: string | null, to?: string): void {
  const slug = getCurrentTenantSlug();
  if (!slug) return;
  rememberEnvironment(slug, name);
  const target = to ? sameOriginPath(to, window.location.origin) : null;
  if (target) {
    window.location.assign(target);
    return;
  }
  const segments = window.location.pathname.split('/').filter(Boolean);
  const id = segments.findIndex((s) => /^[0-9a-f]{8}-[0-9a-f]{4}-/i.test(s));
  window.location.assign(`/${(id < 0 ? segments : segments.slice(0, id)).join('/')}`);
}

/**
 * Adopts `?tenant=<slug>` from the URL, once, before anything reads the selection.
 *
 * <p>The platform console links here to manage one tenant's media or content — it has no
 * media browser of its own and rebuilding one against a cross-tenant API would be a second
 * implementation of a screen that already exists. Without this, those links open whichever
 * tenant this browser last had selected, which is worse than not linking at all: the page
 * looks right and is showing somebody else's workspace.</p>
 *
 * <p>Called from main.tsx before the app renders, so the first request already carries the
 * right header. The parameter is then stripped from the URL, because a tenant pinned in the
 * address bar would silently override the switcher on every later reload.</p>
 *
 * <p>Nothing is trusted here beyond a string: the slug becomes the X-Dcms-Tenant header, which
 * is a request rather than a claim — the server resolves it and TenantMembershipMiddleware
 * refuses any caller who is not a member. A hand-typed slug grants nothing.</p>
 */
export function adoptTenantFromUrl(): void {
  const url = new URL(window.location.href);
  const slug = url.searchParams.get('tenant');
  if (!slug) return;

  setCurrentTenantSlug(slug);
  url.searchParams.delete('tenant');
  // `&environment=<name>` (the platform console opens a given one): a request like the slug,
  // which the server refuses for an environment the user holds no role in.
  const environment = url.searchParams.get('environment');
  if (environment !== null) {
    rememberEnvironment(slug, environment);
    url.searchParams.delete('environment');
  }
  window.history.replaceState({}, '', url.toString());
}

/** The selected tenant SLUG (used as the X-Dcms-Tenant header). */
/**
 * Each tab keeps its own (sessionStorage), so two tabs can work in two workspaces; a new tab
 * starts in the one chosen last (localStorage), then keeps it.
 */
export function getCurrentTenantSlug(): string | null {
  const own = sessionStorage.getItem(STORAGE_KEY);
  if (own) return own;
  const last = localStorage.getItem(STORAGE_KEY);
  if (last) sessionStorage.setItem(STORAGE_KEY, last);
  return last;
}

export function setCurrentTenantSlug(slug: string | null): void {
  if (slug) {
    sessionStorage.setItem(STORAGE_KEY, slug);
    localStorage.setItem(STORAGE_KEY, slug);
  } else {
    sessionStorage.removeItem(STORAGE_KEY);
    localStorage.removeItem(STORAGE_KEY);
  }
}

/**
 * The ambient headers every admin-api call carries.
 *
 * <p>`X-Dcms-Tenant` carries the tenant SLUG (Finbuckle resolves the tenant by identifier), and
 * `X-Dcms-Environment` the environment's name outside production (ADR 0028), in both authentication modes — it names a tenant rather than claiming one, and
 * TenantMembershipMiddleware still refuses a caller who is not a member.</p>
 *
 * <p>No Authorization header, and that absence is the point: it is what tells the edge to
 * attach the session's own (ADR 0014). What goes in its place on a write is the CSRF token.
 * Every hand-rolled fetch in this app builds its headers from here — chat, the IDE agent
 * client, the preview proxy — so this is the one place either had to be said.</p>
 */
export async function adminHeaders(): Promise<Record<string, string>> {
  const headers: Record<string, string> = { ...csrfHeader() };
  const slug = getCurrentTenantSlug();
  if (slug) headers['X-Dcms-Tenant'] = slug;
  const environment = getCurrentEnvironment();
  if (environment) headers['X-Dcms-Environment'] = environment;
  return headers;
}

export function useMyTenants(enabled: boolean) {
  return useQuery({
    queryKey: ['me-tenants'],
    enabled,
    queryFn: async (): Promise<TenantSummary[]> => {
      const res = await fetch(`${adminApiBase}/admin/me/tenants`);
      if (!res.ok) throw new Error(`me/tenants failed: ${res.status}`);
      return res.json();
    },
  });
}
