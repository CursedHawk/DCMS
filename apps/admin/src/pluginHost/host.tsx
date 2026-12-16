import { Component, lazy, Suspense, useMemo, type ComponentType, type ErrorInfo, type ReactNode } from 'react';
import { useNavigate } from '@tanstack/react-router';
import { useQueryClient } from '@tanstack/react-query';
import { useTranslation } from 'react-i18next';
import type { RegistryWidgetsType, WidgetProps } from '@rjsf/utils';
import { AlertTriangle } from 'lucide-react';
import { Button, CenteredSpinner, EmptyState } from '@dcms/ui';
import {
  PluginHostProvider,
  PluginScreenProvider,
  type CodeEditorProps,
  type PluginHost,
  type PluginScreenProps,
  type PluginWidgetProps,
} from '@dcms/plugin-ui';
import { api } from '../lib/api';
import { can, useMyPermissions } from '../lib/permissions';
import { runtimeConfig } from '../runtime-config';
import { adminHeaders, getCurrentTenantSlug } from '../tenants';
import { DataSetView } from '../features/plugins/DataSetView';
import { useDataSets } from '../features/plugins/dataApi';
import { moduleFor, type PluginUiInfo } from './api';
import { usePluginModule } from './modules';
import { useOptionalAi } from '../features/assistant/context';

// Monaco is megabytes: loaded when a screen first shows an editor, never with every plugin page.
const MonacoCodeEditor = lazy(() => import('./CodeEditor').then((m) => ({ default: m.CodeEditor })));

function CodeEditor(props: CodeEditorProps) {
  return (
    <Suspense fallback={<div style={{ height: props.height ?? 240 }} className="w-full rounded-md border" />}>
      <MonacoCodeEditor {...props} />
    </Suspense>
  );
}

// Lazy as well: it renders through this module's own widgets hook, so a static import is a cycle.
const LazySchemaSettings = lazy(() => import('../features/apps/SchemaSettings').then((m) => ({ default: m.SchemaSettings })));

function SchemaSettings(props: { slug: string }) {
  return (
    <Suspense fallback={null}>
      <LazySchemaSettings {...props} />
    </Suspense>
  );
}

/** A data set embedded in a plugin screen: the plugin page's own view, by slug and set id. */
function EmbeddedDataSet({ slug, set }: { slug: string; set: string }) {
  const sets = useDataSets(slug);
  const found = sets.data?.find((s) => s.id === set);
  if (sets.isLoading) return <CenteredSpinner />;
  return found ? <DataSetView slug={slug} set={found} /> : null;
}

/** The console's services for plugin code, built once per render of a plugin frame. */
export function useConsolePluginHost(): PluginHost {
  const navigate = useNavigate();
  const me = useMyPermissions(true);
  const ai = useOptionalAi();
  const setPage = ai?.setPage;
  const setOpen = ai?.setOpen;
  const ask = ai?.ask;
  const qc = useQueryClient();
  return useMemo<PluginHost>(
    () => ({
      api,
      tenant: getCurrentTenantSlug(),
      authHeaders: adminHeaders,
      contentApiBase: runtimeConfig.contentApiBase,
      can: (permission) => can(me.data, permission),
      navigate: (to) => void navigate({ to: to as string }),
      assistant: setPage && setOpen
        ? {
            setContext: setPage,
            open: (prompt) => (prompt && ask ? ask(prompt) : setOpen(true)),
            enableTools: async (instanceId) => {
              await api.put(`/admin/plugins/instances/${instanceId}`, { aiToolsEnabled: true });
              // The assistant's catalog and the screens' view of the switch, both now stale.
              await Promise.all([
                qc.invalidateQueries({ queryKey: ['contracts', 'ai'] }),
                qc.invalidateQueries({ queryKey: ['plugin-ui'] }),
                qc.invalidateQueries({ queryKey: ['plugin-instances'] }),
              ]);
            },
          }
        : undefined,
      components: { DataSet: EmbeddedDataSet, CodeEditor, SchemaSettings },
    }),
    [me.data, navigate, setPage, setOpen, ask, qc],
  );
}

/** Everything a plugin component expects around it: the host and which screen (or widget) it is. */
export function PluginFrame({ screen, children }: { screen: PluginScreenProps; children: ReactNode }) {
  const host = useConsolePluginHost();
  return (
    <PluginHostProvider host={host}>
      <PluginScreenProvider screen={screen}>{children}</PluginScreenProvider>
    </PluginHostProvider>
  );
}

/**
 * Keeps a plugin's failure inside the plugin's area: the menu, the header and every other
 * screen stay usable, and the reader is told whose code failed and what to try.
 */
export class PluginErrorBoundary extends Component<
  { pluginName: string; children: ReactNode },
  { error: Error | null }
> {
  state = { error: null as Error | null };

  static getDerivedStateFromError(error: Error) {
    return { error };
  }

  componentDidCatch(error: Error, info: ErrorInfo) {
    console.error(`Plugin UI (${this.props.pluginName}) failed`, error, info.componentStack);
  }

  render() {
    if (!this.state.error) return this.props.children;
    return <PluginCrashed pluginName={this.props.pluginName} message={this.state.error.message} />;
  }
}

function PluginCrashed({ pluginName, message }: { pluginName: string; message: string }) {
  const { t } = useTranslation();
  return (
    <EmptyState
      icon={AlertTriangle}
      title={t('pluginHost.crashed', { plugin: pluginName })}
      description={t('pluginHost.crashedHint', { message })}
      action={
        <Button variant="outline" onClick={() => window.location.reload()}>
          {t('pluginHost.reload')}
        </Button>
      }
    />
  );
}

/**
 * The RJSF widgets a plugin contributes, each wrapped in that plugin's frame so its hooks work
 * inside a config form. `instance` is the instance whose config the form edits (none while
 * installing).
 */
export function usePluginWidgets(
  plugin: PluginUiInfo | undefined,
  instance: PluginScreenProps['instance'],
): RegistryWidgetsType {
  const module = usePluginModule(plugin?.pluginId, moduleFor(plugin, instance?.id));
  return useMemo(() => {
    const widgets = module.data?.configWidgets ?? {};
    if (!plugin) return {};
    const screen: PluginScreenProps = {
      pluginId: plugin.pluginId,
      screenId: 'config',
      instance,
      instances: plugin.instances,
    };
    return Object.fromEntries(
      Object.entries(widgets).map(([format, Widget]) => {
        const Inner = Widget as ComponentType<PluginWidgetProps>;
        const Wrapped = (props: WidgetProps) => (
          <PluginErrorBoundary pluginName={plugin.name}>
            <PluginFrame screen={screen}>
              <Inner {...(props as unknown as PluginWidgetProps)} />
            </PluginFrame>
          </PluginErrorBoundary>
        );
        Wrapped.displayName = `PluginWidget(${plugin.pluginId}:${format})`;
        return [format, Wrapped];
      }),
    );
  }, [module.data, plugin, instance]);
}
