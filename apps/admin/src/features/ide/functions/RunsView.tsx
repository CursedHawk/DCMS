import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useTranslation } from 'react-i18next';
import { Badge, Button, useDebounced } from '@dcms/ui';
import { RefreshCw } from 'lucide-react';
import { api } from '../../../lib/api';
import { OutcomeView, type TraceEntry } from './RunView';
import { NO_FILTER, runsQuery } from '@dcms/plugin-functions-admin/src/runsTable';
import { useRuns, type RunSummary } from './runs';

interface RunDetail {
  run: RunSummary;
  input?: unknown;
  trigger?: unknown;
  result?: unknown;
  logs?: string | null;
  calls: number;
  trace?: TraceEntry[] | null;
}

/** What a replay hands the Run tab: the function, its input, and what to say started it. */
export interface Replay {
  fn: string;
  saved: { trigger: 'manual' | 'http' | 'row' | 'message' | 'schedule'; input: unknown };
  nonce: number;
}

const TONE = { Pending: 'secondary', Running: 'default', Succeeded: 'success', Failed: 'destructive', Terminated: 'warning' } as const;

/** What a replay says started it: a run from the editor ("test", "manual") kept the trigger it simulated. */
function replayKind(trigger: string, simulated?: string | null): Replay['saved']['trigger'] {
  if ((trigger === 'test' || trigger === 'manual') && simulated) return replayKind(simulated);
  if (trigger === 'row' || trigger === 'relation') return 'row';
  if (trigger === 'schedule' || trigger === 'every') return 'schedule';
  if (trigger === 'message' || trigger === 'http') return trigger;
  return 'manual';
}

/** A run in a list: its status and, unless the list is one function's, its name. */
export function RunRow({ run, active, showFunction = true, onOpen }: { run: RunSummary; active: boolean; showFunction?: boolean; onOpen: () => void }) {
  const { t, i18n } = useTranslation();
  return (
    <button
      type="button"
      className={`flex w-full flex-col gap-0.5 px-2 py-1 text-left hover:bg-muted ${active ? 'bg-muted' : ''}`}
      aria-current={active || undefined}
      onClick={onOpen}
    >
      <span className="flex min-w-0 items-center gap-2">
        <Badge tone={TONE[run.status]}>{run.status}</Badge>
        {showFunction && <span className="truncate font-mono text-xs">{run.function}</span>}
      </span>
      <span className="text-2xs text-muted-foreground">
        {t(`ide.runsTable.triggers.${run.trigger}`, { defaultValue: run.trigger })}{run.runBy ? ` · ${run.runBy}` : ''} · {new Date(run.createdAt).toLocaleString(i18n.language)} · {run.durationMs} ms
      </span>
    </button>
  );
}

const simulatedOf = (trigger: unknown) =>
  trigger && typeof trigger === 'object' && typeof (trigger as { simulated?: unknown }).simulated === 'string' ? (trigger as { simulated: string }).simulated : null;

/** One run in full: its input, what started it, its result or error (frames open the file), host calls and log. */
export function RunDetailView({ functionsApi, id, onReplay }: { functionsApi: string; id: string; onReplay: (replay: Replay) => void }) {
  const { t } = useTranslation();
  const detail = useQuery({
    queryKey: ['functions-run', functionsApi, id],
    queryFn: () => api.get<RunDetail>(`${functionsApi}/runs/${id}`),
  });
  if (detail.isError) return <p className="text-xs text-destructive">{(detail.error as Error).message}</p>;
  if (!detail.data) return null;
  const { run } = detail.data;
  return (
    <div className="space-y-2" data-testid="run-detail-body">
      <div className="font-mono text-xs font-medium">{run.function}</div>
      <div className="text-2xs text-muted-foreground">{t('ide.runs.meta', { deployment: run.deployment, trigger: run.trigger, attempts: run.attempts })}</div>
      {run.runBy && <div className="text-2xs text-muted-foreground">{t('ide.runs.runBy', { who: run.runBy })}</div>}
      <Button
        size="sm"
        variant="outline"
        className="w-full"
        onClick={() => onReplay({ fn: run.function, saved: { trigger: replayKind(run.trigger, simulatedOf(detail.data.trigger)), input: detail.data.input ?? null }, nonce: Date.now() })}
      >
        {t('ide.runs.replay')}
      </Button>
      <p className="text-xs font-medium">{t('ide.runs.input')}</p>
      <pre className="whitespace-pre-wrap break-all rounded bg-muted p-2 font-mono text-xs">{JSON.stringify(detail.data.input ?? null, null, 2)}</pre>
      <OutcomeView
        outcome={{
          status: { Succeeded: 'ok', Failed: 'error', Terminated: 'limit' }[run.status as string] ?? run.status.toLowerCase(),
          result: detail.data.result,
          error: run.error,
          logs: detail.data.logs ?? '',
          calls: detail.data.calls,
          durationMs: run.durationMs,
          trace: detail.data.trace,
        }}
      />
    </div>
  );
}

/**
 * The Runs sidebar view (workbench W4): the app's run history in this environment, newest first,
 * and under it the picked run in full. The search takes any part of a function's name or file
 * ("total", "orders tot", "functions/orders/total.ts"). "Replay against the draft" runs the same
 * input through the Run tab under the editor. Shown to holders of the app's logs permission.
 */
export function RunsView({ functionsApi, initialFunction, onReplay }: {
  functionsApi: string;
  initialFunction?: string;
  onReplay: (replay: Replay) => void;
}) {
  const { t } = useTranslation();
  const [search, setSearch] = useState(initialFunction ?? '');
  const [status, setStatus] = useState('');
  const [page, setPage] = useState(1);
  const [open, setOpen] = useState<string | null>(null);
  const runs = useRuns(functionsApi, runsQuery({ ...NO_FILTER, search: useDebounced(search), status }, page));

  return (
    <div className="flex h-full min-h-0 flex-col text-sm" data-testid="runs-view">
      <div className="flex h-9 shrink-0 items-center gap-1 border-b px-2">
        <span className="flex-1 truncate text-xs font-semibold uppercase tracking-wide text-muted-foreground">{t('ide.runs.title')}</span>
        <Button size="icon" variant="ghost" className="h-7 w-7" aria-label={t('ide.runs.refresh')} onClick={() => void runs.refetch()} disabled={runs.isFetching}>
          <RefreshCw className={runs.isFetching ? 'h-3.5 w-3.5 animate-spin' : 'h-3.5 w-3.5'} />
        </Button>
      </div>
      <div className="flex shrink-0 gap-1 border-b p-2">
        <input
          type="search"
          className="min-w-0 flex-1 rounded border bg-background px-2 py-1 text-xs"
          placeholder={t('ide.runs.filterFunction')}
          aria-label={t('ide.runs.filterFunction')}
          value={search}
          onChange={(e) => {
            setSearch(e.target.value);
            setPage(1);
          }}
        />
        <select
          className="w-24 rounded border bg-background px-1 text-xs"
          value={status}
          aria-label={t('ide.runs.status')}
          onChange={(e) => {
            setStatus(e.target.value);
            setPage(1);
          }}
        >
          <option value="">{t('ide.runs.anyStatus')}</option>
          {Object.keys(TONE).map((s) => (
            <option key={s} value={s}>
              {s}
            </option>
          ))}
        </select>
      </div>
      {/* The list on top, the picked run in full under it: a sidebar is tall and narrow. */}
      <ul className="max-h-[40%] min-h-24 shrink-0 overflow-y-auto border-b">
        {runs.isError && <li className="p-2 text-destructive">{(runs.error as Error).message}</li>}
        {runs.data?.items.length === 0 && <li className="p-2 text-muted-foreground">{t('ide.runs.empty')}</li>}
        {(runs.data?.items ?? []).map((r) => (
          <li key={r.id}>
            <RunRow run={r} active={open === r.id} onOpen={() => setOpen(r.id)} />
          </li>
        ))}
        {(page > 1 || runs.data?.more) && (
          <li className="flex justify-between p-1">
            <Button size="sm" variant="ghost" disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>
              {t('ide.runs.newer')}
            </Button>
            <Button size="sm" variant="ghost" disabled={!runs.data?.more} onClick={() => setPage((p) => p + 1)}>
              {t('ide.runs.older')}
            </Button>
          </li>
        )}
      </ul>
      <div className="min-h-0 flex-1 overflow-y-auto p-2" data-testid="run-detail">
        {open ? <RunDetailView functionsApi={functionsApi} id={open} onReplay={onReplay} /> : <p className="text-xs text-muted-foreground">{t('ide.runs.pick')}</p>}
      </div>
    </div>
  );
}
