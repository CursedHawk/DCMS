import { useMemo } from 'react';
import { useQueries, useQuery } from '@tanstack/react-query';
import { usePluginApi, usePluginHost, usePluginT } from '@dcms/plugin-ui';
import type { AppConfig, TableDef } from './api';

export interface FunctionsApp {
  id: string;
  pluginId: string;
  slug: string;
  name: string;
  enabled: boolean;
  aiToolsEnabled?: boolean;
}

export interface CodeFunction {
  name: string;
  description?: string | null;
  triggers: Array<Record<string, unknown>>;
  http: string[];
  uses: { tables?: Record<string, string[]> };
}

/** The workspace's Functions apps, each with those of its functions that work with this app's tables (ADR 0029). */
export function useAppFunctions(slug: string, enabled = true) {
  const api = usePluginApi();
  const instances = useQuery({
    queryKey: ['plugin-instances'],
    queryFn: () => api.get<FunctionsApp[]>('/admin/plugins/instances'),
    enabled,
  });
  const installed = useMemo(() => (instances.data ?? []).filter((i) => i.pluginId === 'functions' && i.enabled), [instances.data]);
  return {
    isLoading: instances.isLoading,
    apps: useQueries({
      queries: (enabled ? installed : []).map((app) => ({
        queryKey: ['functions', app.slug, 'overview'],
        queryFn: () =>
          api.post<{ live: number | null; functions: CodeFunction[] }>(
            `/admin/contracts/functions.code@1/Overview?instance=${encodeURIComponent(app.slug)}`, {}),
      })),
      // One value for as long as nothing in it changes: a diagram is drawn from it.
      combine: (overviews) => installed.slice(0, overviews.length).map((app, i) => ({
        app,
        unreadable: overviews[i]!.isError,
        functions: (overviews[i]!.data?.functions ?? []).filter((f) => worksWith(f, `${slug}.`)),
      })),
    }),
  };
}

const triggerOf = (trigger: Record<string, unknown>) => String(trigger.table ?? trigger.relationship ?? '');

const worksWith = (f: CodeFunction, prefix: string) =>
  f.triggers.some((trigger) => triggerOf(trigger).startsWith(prefix)) || Object.keys(f.uses.tables ?? {}).some((table) => table.startsWith(prefix));

export interface TableFunction {
  app: FunctionsApp;
  name: string;
  description?: string | null;
  /** The table's records, or links to them, start it; otherwise it reads or writes them. */
  reacts: boolean;
}

/** The functions one table starts, then those that only use it. */
export function functionsOf(table: TableDef, slug: string, config: AppConfig, apps: { app: FunctionsApp; functions: CodeFunction[] }[]): TableFunction[] {
  const own = `${slug}.${table.apiName}`;
  const starts = new Set([own, ...config.relationships
    .filter((r) => r.sourceTableId === table.id || r.targetTableId === table.id)
    .map((r) => `${slug}.${r.apiName}`)]);
  return apps
    .flatMap(({ app, functions }) => functions.map((f) => ({
      app,
      name: f.name,
      description: f.description,
      // A table and a relationship may share a name: a trigger says which of them it means.
      reacts: f.triggers.some((trigger) => (trigger.table !== undefined ? trigger.table === own : starts.has(triggerOf(trigger)))),
      uses: own in (f.uses.tables ?? {}),
    })))
    .filter((f) => f.reacts || f.uses)
    .map(({ uses: _, ...f }) => f)
    .sort((a, b) => Number(b.reacts) - Number(a.reacts) || a.name.localeCompare(b.name));
}

/** Asks the assistant for a function that works with this app, letting it into the Functions app first. */
export function useAutomate(slug: string, appName: string) {
  const { t } = usePluginT();
  const host = usePluginHost();
  const { assistant } = host;
  return assistant && (async (app: FunctionsApp) => {
    if (!app.aiToolsEnabled) await assistant.enableTools(app.id);
    assistant.open(t('functions.prompt', { app: appName, slug, functions: app.name }));
  });
}
