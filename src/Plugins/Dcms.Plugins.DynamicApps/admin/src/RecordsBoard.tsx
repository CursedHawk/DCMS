import { useState } from 'react';
import { ArrowRightLeft } from 'lucide-react';
import { keepPreviousData, useInfiniteQuery } from '@tanstack/react-query';
import {
  Button,
  DragArea,
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
  LoadFailed,
  toast,
  useDragSource,
  useDropTarget,
} from '@dcms/ui';
import { instancePath, usePluginApi, usePluginT } from '@dcms/plugin-ui';
import { rootKey, type AppConfig, type RecordPage, type RecordQuery, type RecordRow, type TableDef } from './api';
import { display, labelOf, useSetChoice, type Member } from './members';

/** As the validator has it (ConfigValidator.MaxBoardColumns): each column is a query of its own. */
export const MAX_BOARD_COLUMNS = 30;
const PAGE_SIZE = 25;

/** `value: null` is the column of records with no value, or one no longer offered. */
type ColumnDef = { value: string | null; label: string; color?: string };
type CardDrag = { row: RecordRow; from: string | null };
type ColumnDrop = { value: string | null };

/**
 * Records as cards, a column per option of a choice field; dropping a card in another column
 * saves that choice. Cards stand in the view's order, so where one lands is the sort's to say:
 * nothing about a card's place is stored (ADR 0049).
 */
export function RecordsBoard({ slug, config, table, member, shown, query, mayMove, onOpen }: {
  slug: string;
  config: AppConfig;
  table: TableDef;
  member: Member;
  /** The view's columns: the first names the card, the rest are its lines. */
  shown: Member[];
  query: Pick<RecordQuery, 'search' | 'sort' | 'filter'>;
  mayMove: boolean;
  onOpen: (row: RecordRow) => void;
}) {
  const { t } = usePluginT();
  const save = useSetChoice(slug, table.apiName, member);
  // Cards dropped and not yet read back: shown where they were put, or they would jump back first.
  const [moving, setMoving] = useState<ReadonlyMap<string, { row: RecordRow; to: string | null }>>(new Map());
  const lines = shown.filter((m) => m.id !== member.id);
  const title = lines[0] ?? { id: '', apiName: 'id', label: '' };
  const required = member.field?.required === true;
  const columns: ColumnDef[] = [...member.options!, { value: null, label: t('records.noValue') }];

  const move = (row: RecordRow, from: string | null, to: string | null) => {
    if (from === to || moving.has(row.id)) return;
    setMoving((now) => new Map(now).set(row.id, { row, to }));
    // Not mutate's own callbacks: they run for the last call only, and cards can move at once.
    save.mutateAsync({ row, value: to })
      .then(() => toast.success(t('records.moved', { column: to === null ? t('records.noValue') : labelOf(member, to) })))
      .catch(() => undefined) // said by the hook
      .finally(() => setMoving((now) => { const next = new Map(now); next.delete(row.id); return next; }));
  };

  return (
    <DragArea<CardDrag, ColumnDrop>
      onDrop={({ row, from }, { value }) => move(row, from, value)}
      overlay={({ row }) => (
        <div className="w-64 truncate rounded-md border bg-card px-3 py-2 text-sm font-medium shadow-lg">{nameOf(row, title, config)}</div>
      )}
    >
      <div className="flex items-start gap-3 overflow-x-auto pb-2" role="group" aria-label={t('records.asBoard', { field: member.label })}>
        {columns.map((column) => (
          <BoardColumn key={column.value ?? ''} slug={slug} config={config} table={table} member={member} column={column} columns={columns}
            required={required} title={title} lines={lines.slice(1)} query={query} mayMove={mayMove} moving={moving} onMove={move} onOpen={onOpen} />
        ))}
      </div>
    </DragArea>
  );
}

function BoardColumn({ slug, config, table, member, column, columns, required, title, lines, query, mayMove, moving, onMove, onOpen }: {
  slug: string;
  config: AppConfig;
  table: TableDef;
  member: Member;
  column: ColumnDef;
  columns: ColumnDef[];
  required: boolean;
  title: Member;
  lines: Member[];
  query: Pick<RecordQuery, 'search' | 'sort' | 'filter'>;
  mayMove: boolean;
  moving: ReadonlyMap<string, { row: RecordRow; to: string | null }>;
  onMove: (row: RecordRow, from: string | null, to: string | null) => void;
  onOpen: (row: RecordRow) => void;
}) {
  const { t, i18n } = usePluginT();
  const api = usePluginApi();
  const here = column.value === null
    ? { field: member.apiName, op: 'nin', value: member.options!.map((o) => o.value) }
    : { field: member.apiName, op: 'eq', value: column.value };
  const body = {
    ...query,
    filter: query.filter ? { and: [query.filter, here] } : here,
    // A linked record by its name rather than its id.
    expand: [title, ...lines].filter((m) => m.lookup).map((m) => m.apiName),
    pageSize: PAGE_SIZE,
  };
  const records = useInfiniteQuery({
    queryKey: [rootKey(slug), 'records', table.apiName, 'board', body],
    queryFn: ({ pageParam }) => api.post<RecordPage>(instancePath(slug, `/_records/${table.apiName}/query`), { ...body, page: pageParam }),
    initialPageParam: 1,
    getNextPageParam: (last) => (last.items.length === last.pageSize ? last.page + 1 : undefined),
    placeholderData: keepPreviousData,
  });
  const first = records.data?.pages[0];
  // A record that moved up a page between two reads is in both; it is one card.
  const read = [...new Map((records.data?.pages ?? []).flatMap((p) => p.items).map((row) => [row.id, row])).values()];
  const arriving = [...moving.values()].filter((m) => m.to === column.value).map((m) => m.row);
  const rows = [...arriving, ...read.filter((row) => !moving.has(row.id))];
  const droppable = mayMove && !(required && column.value === null);
  const { ref, over } = useDropTarget<CardDrag, ColumnDrop>({
    id: `column:${column.value ?? ''}`,
    data: { value: column.value },
    disabled: !droppable,
    accepts: (card) => card.from !== column.value,
  });

  // Nothing is without a value where one is required, unless its option was taken away.
  if (column.value === null && required && !records.isError && rows.length === 0) return null;
  return (
    <section ref={ref} aria-label={column.label}
      className={`flex max-h-[70vh] w-72 shrink-0 flex-col rounded-md border bg-muted/30 ${over ? 'ring-2 ring-primary' : ''}`}>
      <h3 className="flex items-center gap-2 border-b px-3 py-2 text-sm font-medium">
        {column.color ? <span className="size-2.5 shrink-0 rounded-full" style={{ backgroundColor: column.color }} aria-hidden /> : null}
        <span className="truncate">{column.label}</span>
        <span className="ml-auto text-xs font-normal text-muted-foreground">{first ? `${first.total}${first.totalCapped ? '+' : ''}` : ''}</span>
      </h3>
      <ul className="min-h-16 flex-1 space-y-2 overflow-y-auto p-2">
        {records.isError ? (
          <li><LoadFailed title={t('common.loadFailed')} retryLabel={t('common.retry')} onRetry={() => void records.refetch()} /></li>
        ) : null}
        {rows.map((row) => (
          <Card key={row.id} row={row} name={nameOf(row, title, config)} from={column.value} columns={columns} required={required}
            mayMove={mayMove} busy={moving.has(row.id)} onMove={onMove} onOpen={() => onOpen(collapsed(row, [title, ...lines]))}
            lines={lines.map((m) => ({ id: m.id, label: m.label, text: m.lookup ? nameOf(row, m, config) : display(row[m.apiName], m, i18n.language) }))
              .filter((line) => line.text !== '')} />
        ))}
        {records.isSuccess && rows.length === 0 ? <li className="px-1 py-2 text-xs text-muted-foreground">{t('records.none')}</li> : null}
        {records.hasNextPage ? (
          <li>
            <Button variant="ghost" size="sm" className="w-full" disabled={records.isFetchingNextPage} onClick={() => void records.fetchNextPage()}>
              {t('records.more')}
            </Button>
          </li>
        ) : null}
      </ul>
    </section>
  );
}

function Card({ row, name, from, lines, columns, required, mayMove, busy, onMove, onOpen }: {
  row: RecordRow;
  name: string;
  from: string | null;
  lines: { id: string; label: string; text: string }[];
  columns: ColumnDef[];
  required: boolean;
  mayMove: boolean;
  busy: boolean;
  onMove: (row: RecordRow, from: string | null, to: string | null) => void;
  onOpen: () => void;
}) {
  const { t } = usePluginT();
  const { ref, dragging } = useDragSource<CardDrag>({ id: `card:${row.id}`, data: { row, from }, disabled: !mayMove || busy });
  return (
    <li ref={ref} aria-busy={busy || undefined}
      className={`rounded-md border bg-card p-2 text-sm shadow-xs ${mayMove ? 'cursor-grab' : ''} ${dragging || busy ? 'opacity-50' : ''}`}>
      <div className="flex items-start gap-1">
        <button type="button" className="min-w-0 flex-1 truncate text-left font-medium hover:underline" onClick={onOpen}>{name}</button>
        {mayMove ? (
          <DropdownMenu>
            <DropdownMenuTrigger asChild>
              <Button variant="ghost" size="icon" className="-mr-1 -mt-1 size-7" disabled={busy} aria-label={t('records.move', { name })}>
                <ArrowRightLeft className="size-3.5" />
              </Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent align="end">
              {columns.filter((c) => c.value !== from && !(required && c.value === null)).map((c) => (
                <DropdownMenuItem key={c.value ?? ''} onSelect={() => onMove(row, from, c.value)}>{c.label}</DropdownMenuItem>
              ))}
            </DropdownMenuContent>
          </DropdownMenu>
        ) : null}
      </div>
      {lines.length > 0 ? (
        <dl className="mt-1 space-y-0.5 text-xs">
          {lines.map((line) => (
            <div key={line.id} className="flex gap-1">
              <dt className="shrink-0 text-muted-foreground">{line.label}:</dt>
              <dd className="truncate">{line.text}</dd>
            </div>
          ))}
        </dl>
      ) : null}
    </li>
  );
}

/** What a card calls a value: a linked record by its primary field, a record with no name by its id. */
function nameOf(row: RecordRow, member: Member, config: AppConfig): string {
  const value = row[member.apiName];
  if (member.lookup && value && typeof value === 'object') {
    const target = config.tables.find((x) => x.id === member.lookup!.targetTableId);
    const primary = target?.fields.find((f) => f.id === target.primaryFieldId)?.apiName;
    const linked = value as Record<string, unknown>;
    return String((primary ? linked[primary] : undefined) ?? linked.id ?? '');
  }
  return value === null || value === undefined || value === '' ? (member.lookup ? '' : row.id) : String(value);
}

/** The record as its form edits it: a lookup is the linked record's id. */
function collapsed(row: RecordRow, members: Member[]): RecordRow {
  const next = { ...row };
  for (const m of members) {
    const value = row[m.apiName];
    if (m.lookup && value && typeof value === 'object') next[m.apiName] = (value as { id?: string }).id;
  }
  return next;
}
