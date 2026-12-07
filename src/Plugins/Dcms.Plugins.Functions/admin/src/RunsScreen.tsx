import { useMemo, useState } from 'react';
import { Button, DataTable, LoadFailed, useDebounced } from '@dcms/ui';
import { usePluginHost, usePluginT, type PluginScreenProps } from '@dcms/plugin-ui';
import { useRepo, useRun, useRuns } from './api';
import { NO_FILTER, RunFilterBar, runColumns, type RunFilter, type Translate } from './runsTable';

/** Every run, newest first: what started it, what it got, what it gave back and what it logged. */
export function RunsScreen({ instance }: PluginScreenProps) {
  const slug = instance!.slug;
  const { t, i18n } = usePluginT();
  const [filter, setFilter] = useState<RunFilter>(NO_FILTER);
  const [page, setPage] = useState(1);
  const runs = useRuns(slug, useDebounced(filter), page);
  const [open, setOpen] = useState<string | null>(null);
  const run = useRun(slug, open);
  const host = usePluginHost();
  const repo = useRepo(slug);
  // The editor's Runs tab: the same history beside the code, with replay against the draft.
  const openInEditor = (fn: string) => {
    const search = new URLSearchParams({ name: instance!.name, slug, kind: 'functions', runs: fn });
    host.navigate(`/repos/${repo.data!.id}/code?${search}`);
  };

  const tt = useMemo<Translate>(() => (k, vars) => String(t(`runsTable.${k}`, vars ?? {})), [t]);
  const columns = useMemo(() => runColumns(tt, i18n.language), [tt, i18n.language]);

  return (
    <div className="space-y-4 pt-2">
      <RunFilterBar className="mb-0" value={filter} t={tt} onChange={(next) => { setFilter(next); setPage(1); }} />
      <DataTable rows={runs.data?.items ?? []} columns={columns} rowKey={(r) => r.id} isLoading={runs.isLoading}
        error={runs.isError ? <LoadFailed title={t('common.loadFailed')} retryLabel={t('common.retry')} onRetry={() => void runs.refetch()} /> : undefined}
        empty={t('runs.empty')} onRowClick={(r) => setOpen(r.id === open ? null : r.id)} />
      <div className="flex justify-end gap-2">
        <Button variant="outline" size="sm" disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>{t('runs.newer')}</Button>
        <Button variant="outline" size="sm" disabled={!runs.data?.more} onClick={() => setPage((p) => p + 1)}>{t('runs.older')}</Button>
      </div>
      {open && run.data ? (
        <section className="space-y-3 rounded-lg border p-4">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h3 className="text-sm font-semibold">{t('runs.detail', { function: run.data.run.function, deployment: run.data.run.deployment })}</h3>
            {repo.data ? (
              <Button variant="outline" size="sm" onClick={() => openInEditor(run.data!.run.function)}>{t('runs.openInEditor')}</Button>
            ) : null}
          </div>
          {run.data.run.runBy ? <p className="text-xs text-muted-foreground">{t('runs.runBy', { who: run.data.run.runBy })}</p> : null}
          {run.data.run.error ? <p className="text-sm text-destructive">{run.data.run.error}</p> : null}
          <Block title={t('runs.input')} value={run.data.input} />
          <Block title={t('runs.result')} value={run.data.result} />
          <Block title={t('runs.triggerDetail')} value={run.data.trigger} />
          <div className="space-y-1">
            <p className="text-xs font-medium text-muted-foreground">{t('runs.logs')}</p>
            <pre className="max-h-80 overflow-auto rounded-md bg-muted p-3 text-xs">{run.data.logs || t('runs.noLogs')}</pre>
          </div>
          <p className="text-xs text-muted-foreground">
            {t('runs.meta', { attempts: run.data.run.attempts, calls: run.data.calls, depth: run.data.depth })}
          </p>
        </section>
      ) : null}
    </div>
  );
}

function Block({ title, value }: { title: string; value: unknown }) {
  if (value === undefined || value === null) return null;
  return (
    <div className="space-y-1">
      <p className="text-xs font-medium text-muted-foreground">{title}</p>
      <pre className="max-h-60 overflow-auto rounded-md bg-muted p-3 text-xs">{JSON.stringify(value, null, 2)}</pre>
    </div>
  );
}
