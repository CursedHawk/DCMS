import { Badge, FilterBar, Input, type Column } from '@dcms/ui';

/**
 * The run history as a table with its search, shared by the app's Runs screen and the editor's
 * Run tab (which imports this file, so it takes no plugin hooks: each host passes its own `t`,
 * scoped to where it keeps these strings, `runsTable.*`).
 */

export type RunStatus = 'Pending' | 'Running' | 'Succeeded' | 'Failed' | 'Terminated';

export interface RunSummary {
  id: string;
  function: string;
  /** The deployment's number; 0 is a test of the editor's draft. */
  deployment: number;
  /** What started it; "test" is the editor running the draft. */
  trigger: string;
  status: RunStatus;
  attempts: number;
  error?: string | null;
  durationMs: number;
  createdAt: string;
  finishedAt?: string | null;
  /** Who ran it: a member's email or name then, or "API key: …"; null when a trigger started it or nobody signed in. */
  runBy?: string | null;
}

/** What the search bar holds, as typed: every part optional, all of them together. */
export interface RunFilter {
  /** Part of a function's name or file. */
  search: string;
  /** A phrase in the input, result, error, log or trigger. */
  text: string;
  status: string;
  trigger: string;
  /** datetime-local values: the browser's own time. */
  from: string;
  to: string;
  deployment: string;
  minMs: string;
  /** Part of who ran it: an email, a name or an API key's name. */
  runBy: string;
}

export const NO_FILTER: RunFilter = { search: '', text: '', status: '', trigger: '', from: '', to: '', deployment: '', minMs: '', runBy: '' };

export const RUN_STATUSES: RunStatus[] = ['Pending', 'Running', 'Succeeded', 'Failed', 'Terminated'];

/** What can start a run (RunSimulation's kinds on the server), the editor's test first. */
export const RUN_TRIGGERS = ['test', 'manual', 'http', 'row', 'relation', 'app', 'message', 'schedule', 'every', 'event', 'websocket', 'job', 'invoke'];

export const STATUS_TONE: Record<RunStatus, 'default' | 'secondary' | 'success' | 'warning' | 'destructive'> = {
  Pending: 'secondary',
  Running: 'default',
  Succeeded: 'success',
  Failed: 'destructive',
  Terminated: 'warning',
};

export type Translate = (key: string, vars?: Record<string, unknown>) => string;

/** The query string GET /_functions/runs takes; `function` pins one function exactly. */
export function runsQuery(filter: RunFilter, page: number, fn?: string): string {
  const query = new URLSearchParams({ page: String(page) });
  const set = (name: string, value: string) => {
    if (value.trim()) query.set(name, value.trim());
  };
  if (fn) query.set('function', fn);
  set('search', filter.search);
  set('text', filter.text);
  set('status', filter.status);
  set('trigger', filter.trigger);
  set('runBy', filter.runBy);
  for (const [name, value] of [['from', filter.from], ['to', filter.to]] as const) {
    const at = value ? new Date(value) : null;
    if (at && !Number.isNaN(at.getTime())) query.set(name, at.toISOString());
  }
  if (/^\d+$/.test(filter.deployment.trim())) set('deployment', filter.deployment);
  if (/^\d+$/.test(filter.minMs.trim())) set('minMs', filter.minMs);
  return query.toString();
}

/** How many filters besides the search box are narrowing the list. */
export function activeFilters(filter: RunFilter): number {
  return (['text', 'status', 'trigger', 'runBy', 'from', 'to', 'deployment', 'minMs'] as const).filter((k) => filter[k].trim() !== '').length;
}

export function triggerLabel(t: Translate, trigger: string): string {
  return t(`triggers.${trigger}`, { defaultValue: trigger });
}

/** The search: name or file, text anywhere in a run, status, what started it, who ran it, when, deployment, how slow. */
export function RunFilterBar({ value, onChange, t, children, className }: {
  value: RunFilter;
  onChange: (next: RunFilter) => void;
  t: Translate;
  /** Host-specific controls, placed after the shared ones. */
  children?: React.ReactNode;
  className?: string;
}) {
  const set = (patch: Partial<RunFilter>) => onChange({ ...value, ...patch });
  const select = 'h-9 rounded-md border bg-background px-2 text-sm';
  return (
    <FilterBar
      className={className}
      search={value.search}
      onSearchChange={(search) => set({ search })}
      searchPlaceholder={t('search')}
      activeCount={activeFilters(value)}
      onClear={() => onChange({ ...NO_FILTER, search: value.search })}
      clearLabel={t('clear')}
    >
      <Input className="w-56" type="search" placeholder={t('text')} aria-label={t('text')} value={value.text} onChange={(e) => set({ text: e.target.value })} />
      <select className={select} aria-label={t('status')} value={value.status} onChange={(e) => set({ status: e.target.value })}>
        <option value="">{t('anyStatus')}</option>
        {RUN_STATUSES.map((s) => (
          <option key={s} value={s}>
            {t(`statuses.${s}`)}
          </option>
        ))}
      </select>
      <select className={select} aria-label={t('trigger')} value={value.trigger} onChange={(e) => set({ trigger: e.target.value })}>
        <option value="">{t('anyTrigger')}</option>
        {RUN_TRIGGERS.map((k) => (
          <option key={k} value={k}>
            {triggerLabel(t, k)}
          </option>
        ))}
      </select>
      <Input className="w-44" type="search" placeholder={t('runBy')} aria-label={t('runBy')} value={value.runBy} onChange={(e) => set({ runBy: e.target.value })} />
      <label className="flex items-center gap-1 text-xs text-muted-foreground">
        {t('from')}
        <Input className="w-48" type="datetime-local" aria-label={t('from')} value={value.from} onChange={(e) => set({ from: e.target.value })} />
      </label>
      <label className="flex items-center gap-1 text-xs text-muted-foreground">
        {t('to')}
        <Input className="w-48" type="datetime-local" aria-label={t('to')} value={value.to} onChange={(e) => set({ to: e.target.value })} />
      </label>
      <Input className="w-28" inputMode="numeric" placeholder={t('deployment')} aria-label={t('deployment')} value={value.deployment}
        onChange={(e) => set({ deployment: e.target.value })} />
      <Input className="w-32" inputMode="numeric" placeholder={t('minMs')} aria-label={t('minMs')} value={value.minMs}
        onChange={(e) => set({ minMs: e.target.value })} />
      {children}
    </FilterBar>
  );
}

/** The table's columns: a test of the draft says so, in its source and its deployment. */
export function runColumns(t: Translate, locale: string, { showFunction = true }: { showFunction?: boolean } = {}): Column<RunSummary>[] {
  const columns: Column<RunSummary>[] = [
    { id: 'status', header: t('columns.status'), cell: (r) => <Badge tone={STATUS_TONE[r.status]}>{t(`statuses.${r.status}`)}</Badge> },
    {
      id: 'trigger',
      header: t('columns.trigger'),
      cell: (r) => (r.trigger === 'test' ? <Badge tone="outline">{triggerLabel(t, 'test')}</Badge> : triggerLabel(t, r.trigger)),
    },
    {
      id: 'runBy',
      header: t('columns.runBy'),
      cell: (r) => r.runBy ?? <span className="text-muted-foreground">{t(r.trigger === 'http' ? 'anonymous' : 'automatic')}</span>,
      sortValue: (r) => r.runBy ?? null,
    },
    { id: 'deployment', header: t('columns.deployment'), align: 'right', cell: (r) => (r.deployment === 0 ? t('draft') : `#${r.deployment}`) },
    { id: 'duration', header: t('columns.duration'), align: 'right', cell: (r) => `${r.durationMs} ms`, sortValue: (r) => r.durationMs },
    { id: 'when', header: t('columns.when'), cell: (r) => new Date(r.createdAt).toLocaleString(locale), sortValue: (r) => r.createdAt },
  ];
  return showFunction
    ? [{ id: 'function', header: t('columns.function'), primary: true, cell: (r) => <span className="font-mono">{r.function}</span> }, ...columns]
    : columns;
}
