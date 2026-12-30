import { useQuery } from '@tanstack/react-query';
import { Suspense, lazy, useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { CenteredSpinner, DesktopRequired, LoadFailed } from '@dcms/ui';
import { api } from '../../lib/api';
import { EditorLoading } from '../site-source/ActivityBar';
import { EditorHeader } from './EditorHeader';
import { StaticSitePage } from './StaticSitePage';

const MODE_LABEL: Record<string, string> = {
  ReactApp: 'sites.modeReactApp',
  NodeApp: 'sites.modeNodeApp',
  ReactBuilder: 'sites.modeReactBuilder',
  StaticPrerender: 'sites.modeStaticPrerender',
};

// The visual builder and the code IDE are both heavy (GrapesJS and Monaco
// respectively); keep them lazy and load only the one this render mode needs.
const BuilderPage = lazy(() =>
  import('../builder/BuilderPage').then((m) => ({ default: m.BuilderPage })),
);
const IdePage = lazy(() => import('../ide/IdePage').then((m) => ({ default: m.IdePage })));
const VisualBuilderPage = lazy(() =>
  import('../visual/VisualBuilderPage').then((m) => ({ default: m.VisualBuilderPage })),
);

/**
 * Entry point for /sites/$siteId. Static-files sites get the upload/publish
 * surface; ReactApp and NodeApp sites get the code IDE; ReactBuilder sites
 * get the Mode D visual React builder; StaticPrerender sites get the visual
 * builder over their HTML/CSS source.
 */
export function SiteWorkspace({ siteId, isolated = false }: { siteId: string; isolated?: boolean }) {
  const { t } = useTranslation();
  const site = useQuery({
    queryKey: ['site', siteId],
    queryFn: () => api.get<{ renderMode: string; name: string; runnerUrl?: string | null }>(`/admin/sites/${siteId}`),
  });

  /*
   * A NodeApp site's preview shares memory between workers, which a browser allows only in a page
   * served cross-origin isolated: nginx sends those headers for /sites/{id}/node and nowhere else,
   * since they cut the page off from popups and from anything another site serves. They belong to the
   * document, so both ways in and out are page loads.
   */
  const node = site.data?.renderMode === 'NodeApp';
  const elsewhere = site.data !== undefined && node !== isolated;
  useEffect(() => {
    if (elsewhere) window.location.replace(`/sites/${siteId}${node ? '/node' : ''}`);
  }, [elsewhere, node, siteId]);
  useEffect(() => {
    if (!isolated) return;
    return () => {
      // Once the address has changed: not for React's second mount in development.
      setTimeout(() => window.crossOriginIsolated && !/\/node\/?$/.test(window.location.pathname) && window.location.reload());
    };
  }, [isolated]);

  if (site.isLoading || elsewhere) return <CenteredSpinner label={t('common.loading')} />;
  // Focus mode draws no app chrome, so a failure keeps the editor's header and its way back.
  if (site.isError) {
    return (
      <>
        <EditorHeader name={undefined} mode={t('sites.title')} />
        <LoadFailed onRetry={() => void site.refetch()} />
      </>
    );
  }
  // Mode C is a file drop and a publish button, which works anywhere. The other two are
  // editors and are gated below the desktop breakpoint — see DesktopRequired.
  if (site.data?.renderMode === 'StaticFiles') return <StaticSitePage siteId={siteId} />;

  return (
    <DesktopRequired
      header={
        <EditorHeader
          name={site.data?.name}
          mode={t(MODE_LABEL[site.data?.renderMode ?? ''] ?? 'sites.title')}
        />
      }
      labels={{
        title: t('sites.desktopOnly.title'),
        description: t('sites.desktopOnly.description'),
        continueAnyway: t('sites.desktopOnly.continueAnyway'),
      }}
    >
      {/* Inside the gate, so a phone does not download Monaco or GrapesJS to be told it
          cannot use them. */}
      <Suspense fallback={<EditorLoading />}>
        {site.data?.renderMode === 'ReactApp' ? (
          <IdePage siteId={siteId} />
        ) : node ? (
          <IdePage siteId={siteId} runnerUrl={site.data?.runnerUrl ?? undefined} />
        ) : site.data?.renderMode === 'ReactBuilder' ? (
          <VisualBuilderPage siteId={siteId} />
        ) : (
          <BuilderPage siteId={siteId} />
        )}
      </Suspense>
    </DesktopRequired>
  );
}
