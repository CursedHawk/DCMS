import { useQuery } from '@tanstack/react-query';
import { api } from '../lib/api';
import { getCurrentTenantSlug } from '../tenants';

export interface PluginScreenInfo {
  id: string;
  title: string;
  titles: Record<string, string> | null;
  description: string | null;
  scope: 'plugin' | 'instance';
  icon: string | null;
  permission: string;
  /** Its group in the app's sub-navigation: the app's work, or under Admin. */
  section: 'work' | 'admin';
  /**
   * Whether the signed-in member may open it on some instance. Plugin permissions are held per
   * instance: in an app, check `permission` on the app's instance (`resolvePermission`).
   */
  allowed: boolean;
}

/** Where a plugin's admin UI module comes from: compiled into the console, or an installed plugin's folder. */
export type PluginModuleRef =
  { kind: 'builtin'; key: string } | { kind: 'url'; url: string; css: string | null };

export interface PluginUiInfo {
  pluginId: string;
  name: string;
  icon: string | null;
  /** The plugin version this platform runs (ADR 0047). */
  version?: string;
  source: string;
  module: PluginModuleRef | null;
  /** Older builds serving apps here, with their own screens when their package has them. */
  versions?: { version: string; module: PluginModuleRef | null }[];
  screens: PluginScreenInfo[];
  instances: {
    id: string;
    slug: string;
    name: string;
    enabled: boolean;
    aiToolsEnabled?: boolean;
    /** The version the app is pinned to, and the build serving it. */
    version?: string;
    build?: string;
  }[];
}

/**
 * The screens module for an app (ADR 0047): its older build's own when it runs one that brought
 * screens, otherwise the current one. Outside an app, the current one.
 */
export function moduleFor(
  plugin: PluginUiInfo | undefined,
  instanceId?: string | null,
): PluginModuleRef | null | undefined {
  if (!plugin) return undefined;
  const build = instanceId ? plugin.instances.find((i) => i.id === instanceId)?.build : undefined;
  if (!build || build === plugin.version) return plugin.module;
  return plugin.versions?.find((v) => v.version === build)?.module ?? plugin.module;
}

/** GET /admin/plugin-ui: every plugin's screens, UI module and instances (docs/adr/0019). */
export function usePluginUi() {
  const tenant = getCurrentTenantSlug();
  return useQuery({
    queryKey: ['plugin-ui', tenant],
    staleTime: 60_000,
    queryFn: () => api.get<PluginUiInfo[]>('/admin/plugin-ui'),
  });
}

/** A screen's title in the reader's language, falling back to the plugin's English. */
export function screenTitle(
  screen: Pick<PluginScreenInfo, 'title' | 'titles'>,
  language: string,
): string {
  return screen.titles?.[language] ?? screen.titles?.[language.split('-')[0]] ?? screen.title;
}
