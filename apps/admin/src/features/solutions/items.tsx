import { ArrowRightLeft, Search } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Badge,
  Button,
  type Column,
  DataTable,
  Input,
  LoadFailed,
  SectionHeader,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  toastApiError,
} from '@dcms/ui';
import { followJob } from '../jobs/wait';
import { type Solution, type SolutionItem, useSolutionItems, useSolutionMutations } from '../environments/api';

/**
 * What a solution owns in the environment on the page (ADR 0045: exactly one owner per item), and
 * moving items to another solution installed there: one job, a commit in both repositories.
 */
export function ItemsTab({ solution, others, canMove }: { solution: Solution; others: Solution[]; canMove: boolean }) {
  const { t } = useTranslation();
  const items = useSolutionItems(solution.id);
  const { move } = useSolutionMutations();
  const [query, setQuery] = useState('');
  const [kind, setKind] = useState('all');
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [to, setTo] = useState('');
  const targets = others.filter((s) => s.installedHere);

  const all = items.data ?? [];
  const kinds = [...new Set(all.map((i) => i.kind))].sort((a, b) => a.localeCompare(b));
  const q = query.trim().toLowerCase();
  const rows = all.filter((i) => (kind === 'all' || i.kind === kind) && (!q || i.label.toLowerCase().includes(q) || i.key.toLowerCase().includes(q)));
  const kindLabel = (k: string) => t(`deployments.kinds.${k}`, { defaultValue: k });

  const columns: Column<SolutionItem>[] = [
    { id: 'label', header: t('solutions.items.name'), primary: true, cell: (i) => <span className="[overflow-wrap:anywhere]">{i.label}</span>, sortValue: (i) => i.label },
    { id: 'kind', header: t('solutions.items.kind'), cell: (i) => <Badge tone="outline">{kindLabel(i.kind)}</Badge>, sortValue: (i) => kindLabel(i.kind), width: '12rem' },
    { id: 'key', header: t('solutions.items.key'), cell: (i) => <code className="text-xs [overflow-wrap:anywhere]">{i.key}</code>, sortValue: (i) => i.key },
  ];

  if (items.isError) return <LoadFailed onRetry={() => void items.refetch()} />;

  return (
    <div className="flex flex-col gap-4">
      <SectionHeader title={t('solutions.items.title')} description={t('solutions.items.hint')} />
      <div className="flex flex-col gap-2 sm:flex-row sm:items-center">
        <div className="relative flex-1">
          <Search className="pointer-events-none absolute left-2.5 top-2.5 h-4 w-4 text-muted-foreground" aria-hidden />
          <Input className="pl-8" placeholder={t('solutions.items.search')} aria-label={t('solutions.items.search')} value={query} onChange={(e) => setQuery(e.target.value)} />
        </div>
        <Select value={kind} onValueChange={setKind}>
          <SelectTrigger className="w-full sm:w-48" aria-label={t('solutions.items.kind')}>
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value="all">{t('solutions.items.allKinds')}</SelectItem>
            {kinds.map((k) => (
              <SelectItem key={k} value={k}>
                {kindLabel(k)}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
      </div>
      {canMove && targets.length > 0 && selected.size > 0 ? (
        <div className="flex flex-wrap items-center gap-2 rounded-md border bg-muted/40 p-2 text-sm" role="region" aria-label={t('solutions.items.selection')}>
          <span>{t('solutions.items.selected', { count: selected.size })}</span>
          <span className="flex-1" />
          <Select value={to} onValueChange={setTo}>
            <SelectTrigger className="h-8 w-48" aria-label={t('solutions.items.moveTo')}>
              <SelectValue placeholder={t('solutions.items.moveTo')} />
            </SelectTrigger>
            <SelectContent>
              {targets.map((s) => (
                <SelectItem key={s.id} value={s.id}>
                  {s.displayName}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
          <Button
            size="sm"
            disabled={!to || move.isPending}
            onClick={() =>
              move.mutate(
                { solution: to, items: [...selected] },
                {
                  onSuccess: ({ jobId }) => {
                    setSelected(new Set());
                    void followJob(t, jobId, { loading: t('jobs.kinds.solutionsMove.title'), success: t('solutions.items.moved') }).catch(() => undefined);
                  },
                  onError: (err) => toastApiError(err, t),
                },
              )
            }
          >
            <ArrowRightLeft className="h-4 w-4" /> {t('solutions.items.move')}
          </Button>
        </div>
      ) : null}
      <DataTable
        rows={rows}
        columns={columns}
        rowKey={(i) => i.id}
        isLoading={items.isLoading}
        defaultSort={{ columnId: 'kind' }}
        empty={<p className="p-6 text-center text-sm text-muted-foreground">{t(all.length ? 'solutions.items.noMatch' : 'solutions.items.none')}</p>}
        selection={canMove && targets.length > 0 ? { selected, onChange: setSelected } : undefined}
        caption={t('solutions.items.title')}
      />
    </div>
  );
}
