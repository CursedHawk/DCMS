import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import * as icons from 'lucide-react';
import type { LucideIcon } from 'lucide-react';
import { Plug } from 'lucide-react';
import { api } from '../lib/api';
import { getCurrentTenantSlug } from '../tenants';

export interface NavResponseItem {
  to: string;
  /** Platform entries: an i18n key. Plugin entries: null, with `label`/`labels` instead. */
  labelKey: string | null;
  /** A lucide icon name. Unknown names fall back to the plugin glyph. */
  icon: string;
  group: string;
  /**
   * An app's name: its instance's, tenant-authored ("Press kit"), and deliberately NOT run through
   * i18n — there is no key for a name somebody typed. Null on platform entries.
   */
  label: string | null;
  /** The plugin an app is (Dynamic Apps), for a second line or a tooltip. */
  detail?: string | null;
  /** An app's work screens and content collections; the command palette lists them under the app's name. */
  children?: NavResponseChild[] | null;
  /** Left out of this member's own menu; still in the command palette and at its address. */
  hidden?: boolean;
}

export interface NavResponseChild {
  to: string;
  label: string;
  /** The screen's title in other languages, by language code. */
  labels?: Record<string, string> | null;
}

/** The label to draw for an entry, or an app's screen, in `language`. */
export function navLabel(
  item: Pick<NavResponseItem, 'label' | 'to'> & { labelKey?: string | null; labels?: Record<string, string> | null },
  language: string,
  t: (key: string) => string,
): string {
  const own = item.labels?.[language] ?? item.labels?.[language.split('-')[0]] ?? item.label;
  return own ?? (item.labelKey ? t(item.labelKey) : item.to);
}

/**
 * The menu, from the server.
 *
 * <p>It used to be a hard-coded array of sixteen destinations filtered by permission, which
 * cannot answer the question a plugin system creates: a workspace with two Image Gallery
 * instances and no Forms instance should see two gallery entries and no forms entry, and
 * nothing shipped in this bundle knows either fact.</p>
 *
 * <p>Keyed by tenant, because that is exactly what it varies by. `staleTime` is generous and
 * the `plugins` resource tag invalidates it — enabling a plugin changes the menu, and that is
 * the one moment it needs to be immediate.</p>
 */
export function useNavigation(enabled: boolean) {
  const tenant = getCurrentTenantSlug();
  return useQuery({
    queryKey: ['navigation', tenant],
    enabled,
    staleTime: 5 * 60_000,
    queryFn: () => api.get<{ items: NavResponseItem[] }>('/admin/navigation'),
  });
}

/** This member's own menu in this workspace; both lists empty is the workspace's own again. */
export function useSaveMenuLayout() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (layout: { order: string[]; hidden: string[] }) => api.put('/admin/navigation/layout', layout),
    // Waited for, so the menu has changed by the time the dialog closes.
    onSuccess: () => qc.invalidateQueries({ queryKey: ['navigation'] }),
  });
}

/**
 * Resolves a lucide icon name sent by the server.
 *
 * The server names icons rather than sending markup, so a console that does not recognise one
 * shows a generic glyph instead of an empty space. That is the right failure for a client that
 * may be older than the server it is talking to — a new plugin's entry still appears, still
 * navigates, and merely looks generic until the SPA catches up.
 */
export function iconByName(name: string | null | undefined): LucideIcon {
  if (!name) return Plug;
  const found = (icons as unknown as Record<string, unknown>)[name];
  return typeof found === 'function' || typeof found === 'object' ? (found as LucideIcon) : Plug;
}
