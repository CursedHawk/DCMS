import { ArrowDown, ArrowUp, ChevronsUpDown } from 'lucide-react';
import { Fragment, useMemo, useState } from 'react';
import { cn } from '../cn';
import { type OnMove, SortableArea, useSortableItem } from '../dnd';
import { Checkbox } from '../ui/checkbox';
import { Skeleton } from '../ui/skeleton';

export interface Column<T> {
  id: string;
  header: React.ReactNode;
  cell: (row: T) => React.ReactNode;
  /**
   * Makes the column sortable. Returning `null` sorts that row last regardless of direction —
   * an empty cell is not "smallest", it is absent, and burying it at the bottom is what a
   * reader expects in both directions.
   */
  sortValue?: (row: T) => string | number | null;
  /** Sortable by the server: with `onSortChange`, the header toggles the sort and the rows are left as given. */
  sortable?: boolean;
  align?: 'left' | 'right';
  /** Fixes the column width. Anything else shares what is left. */
  width?: string;
  /**
   * The card's heading below the table breakpoint. Exactly one column should set it; without
   * one the first column is used.
   */
  primary?: boolean;
  /** Left out of the card layout — a column that only makes sense beside its neighbours. */
  hideOnCard?: boolean;
  /** A short screen-reader name where `header` is an icon or is empty. */
  srHeader?: string;
}

export interface DataTableLabels {
  loading: string;
  selectRow: string;
  selectAll: string;
  sortBy: (column: string) => string;
}

const DEFAULTS: DataTableLabels = {
  loading: 'Loading…',
  selectRow: 'Select row',
  selectAll: 'Select all',
  sortBy: (column) => `Sort by ${column}`,
};

type Direction = 'asc' | 'desc';

/**
 * The table every list screen in both consoles is built from.
 *
 * <p><b>Below `md` it stops being a table and becomes cards.</b> That is the whole reason this
 * exists rather than more `<Table>` markup: a seven-column table on a phone is either a
 * horizontal scroll nobody finds or a squeeze that makes every column unreadable. Each row
 * becomes a card with one column as its heading and the rest as labelled fields, which is the
 * same information in the shape a narrow screen can hold.</p>
 *
 * <p>Sorting is client-side by default (`sortValue`), which is right only when the table holds
 * the whole list. A list the server pages must sort on the server instead — `sortable` columns
 * plus `sort`/`onSortChange` — or "A to Z" orders only the rows already loaded and restarts on
 * every page.</p>
 */
export function DataTable<T>({
  rows,
  columns,
  rowKey,
  isLoading,
  error,
  empty,
  onRowClick,
  rowClassName,
  selection,
  defaultSort,
  sort: controlledSort,
  onSortChange,
  reorder,
  labels: partialLabels,
  caption,
  className,
}: {
  rows: readonly T[] | undefined;
  columns: readonly Column<T>[];
  rowKey: (row: T) => string;
  isLoading?: boolean;
  /** Rendered instead of the rows. A failed list must not look like an empty one. */
  error?: React.ReactNode;
  empty?: React.ReactNode;
  onRowClick?: (row: T) => void;
  rowClassName?: (row: T) => string | undefined;
  selection?: {
    selected: ReadonlySet<string>;
    onChange: (next: Set<string>) => void;
  };
  defaultSort?: { columnId: string; direction?: Direction };
  /**
   * Server-side sorting, for a list the server pages: the table shows and toggles `sort` and
   * reports it through `onSortChange`, but never reorders the rows itself — a page of a sorted
   * list re-sorted in the browser is a different, wrong order.
   */
  sort?: { columnId: string; direction: Direction } | null;
  onSortChange?: (sort: { columnId: string; direction: Direction } | null) => void;
  /**
   * Rows are put in order by dragging. Leave it out while the rows are a part of the list, or in
   * another order: a place among those says nothing about the list's own.
   */
  reorder?: { onMove: OnMove; label: (row: T) => string };
  labels?: Partial<DataTableLabels>;
  /** Describes the table for screen readers. Visually hidden. */
  caption?: string;
  className?: string;
}) {
  const labels = { ...DEFAULTS, ...partialLabels };
  const [internalSort, setInternalSort] = useState<{
    columnId: string;
    direction: Direction;
  } | null>(
    defaultSort
      ? { columnId: defaultSort.columnId, direction: defaultSort.direction ?? 'asc' }
      : null,
  );
  const controlled = onSortChange !== undefined;
  const sort = controlled ? (controlledSort ?? null) : internalSort;
  const setSort = (next: (current: typeof sort) => typeof sort) =>
    controlled ? onSortChange(next(sort)) : setInternalSort(next);

  const sorted = useMemo(() => {
    if (!rows) return undefined;
    if (!sort || controlled) return rows;
    const column = columns.find((c) => c.id === sort.columnId);
    if (!column?.sortValue) return rows;
    const factor = sort.direction === 'asc' ? 1 : -1;
    return [...rows].sort((a, b) => {
      const left = column.sortValue!(a);
      const right = column.sortValue!(b);
      // Absent values sink in both directions; see the note on `sortValue`.
      if (left === null && right === null) return 0;
      if (left === null) return 1;
      if (right === null) return -1;
      if (typeof left === 'number' && typeof right === 'number') return (left - right) * factor;
      return String(left).localeCompare(String(right)) * factor;
    });
  }, [rows, columns, sort, controlled]);

  const toggleSort = (columnId: string) =>
    setSort((current) =>
      current?.columnId === columnId
        ? current.direction === 'asc'
          ? { columnId, direction: 'desc' }
          : null // third click clears, so a reader can get back to the server's order
        : { columnId, direction: 'asc' },
    );

  if (error) return <>{error}</>;
  if (isLoading) return <LoadingRows columns={columns.length} label={labels.loading} />;
  if (sorted && sorted.length === 0 && empty) return <>{empty}</>;

  const list = sorted ?? [];
  const allKeys = list.map(rowKey);
  const allSelected =
    selection && allKeys.length > 0 && allKeys.every((k) => selection.selected.has(k));
  const someSelected = selection && allKeys.some((k) => selection.selected.has(k));

  const toggleAll = () => {
    if (!selection) return;
    selection.onChange(allSelected ? new Set() : new Set(allKeys));
  };

  const toggleRow = (key: string) => {
    if (!selection) return;
    const next = new Set(selection.selected);
    if (next.has(key)) next.delete(key);
    else next.add(key);
    selection.onChange(next);
  };

  const cardColumns = columns.filter((c) => !c.hideOnCard);
  const primary = cardColumns.find((c) => c.primary) ?? cardColumns[0];

  // The table and the cards are both in the page, one of them hidden, so each is a list of its own.
  const eachRow = (render: (row: T, drag: Drag | null) => React.ReactNode) =>
    reorder ? (
      <SortableArea onMove={reorder.onMove}>
        {list.map((row, index) => (
          <Draggable key={rowKey(row)} id={rowKey(row)} index={index} label={reorder.label(row)}>
            {(drag) => render(row, drag)}
          </Draggable>
        ))}
      </SortableArea>
    ) : (
      list.map((row) => <Fragment key={rowKey(row)}>{render(row, null)}</Fragment>)
    );

  return (
    <div className={className}>
      {/* Table, from md up. */}
      <div className="hidden w-full overflow-x-auto rounded-lg border md:block">
        <table className="w-full caption-bottom text-sm">
          {caption ? <caption className="sr-only">{caption}</caption> : null}
          <thead className="bg-muted/50">
            <tr className="border-b">
              {reorder ? <th className="w-8" /> : null}
              {selection ? (
                <th scope="col" className="w-10 px-3">
                  <Checkbox
                    checked={allSelected ? true : someSelected ? 'indeterminate' : false}
                    onCheckedChange={toggleAll}
                    aria-label={labels.selectAll}
                  />
                </th>
              ) : null}
              {columns.map((column) => {
                const active = sort?.columnId === column.id;
                const Icon = !active
                  ? ChevronsUpDown
                  : sort.direction === 'asc'
                    ? ArrowUp
                    : ArrowDown;
                return (
                  <th
                    key={column.id}
                    scope="col"
                    style={column.width ? { width: column.width } : undefined}
                    aria-sort={
                      active ? (sort.direction === 'asc' ? 'ascending' : 'descending') : undefined
                    }
                    className={cn(
                      'h-10 px-3 align-middle text-xs font-medium text-muted-foreground',
                      column.align === 'right' ? 'text-right' : 'text-left',
                    )}
                  >
                    {column.sortValue || (controlled && column.sortable) ? (
                      <button
                        type="button"
                        onClick={() => toggleSort(column.id)}
                        aria-label={labels.sortBy(column.srHeader ?? String(column.header))}
                        className={cn(
                          'inline-flex items-center gap-1 rounded transition-colors hover:text-foreground',
                          'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring',
                          column.align === 'right' && 'flex-row-reverse',
                          active && 'text-foreground',
                        )}
                      >
                        {column.header}
                        <Icon className="h-3 w-3 shrink-0" aria-hidden />
                      </button>
                    ) : (
                      <>
                        {column.header}
                        {column.srHeader && !column.header ? (
                          <span className="sr-only">{column.srHeader}</span>
                        ) : null}
                      </>
                    )}
                  </th>
                );
              })}
            </tr>
          </thead>
          <tbody className="[&_tr:last-child]:border-0">
            {eachRow((row, drag) => {
              const key = rowKey(row);
              return (
                <tr
                  ref={drag?.ref}
                  onClick={onRowClick ? () => onRowClick(row) : undefined}
                  className={cn(
                    'border-b transition-colors hover:bg-muted/40',
                    onRowClick && 'cursor-pointer',
                    selection?.selected.has(key) && 'bg-primary/[0.06]',
                    rowClassName?.(row),
                    drag?.dragging && 'bg-background shadow-lg',
                  )}
                >
                  {drag ? (
                    <td className="pl-2" onClick={(e) => e.stopPropagation()}>
                      {drag.handle}
                    </td>
                  ) : null}
                  {selection ? (
                    <td className="px-3" onClick={(e) => e.stopPropagation()}>
                      <Checkbox
                        checked={selection.selected.has(key)}
                        onCheckedChange={() => toggleRow(key)}
                        aria-label={labels.selectRow}
                      />
                    </td>
                  ) : null}
                  {columns.map((column) => (
                    <td
                      key={column.id}
                      className={cn(
                        'px-3 py-2.5 align-middle',
                        column.align === 'right' && 'text-right',
                      )}
                    >
                      {column.cell(row)}
                    </td>
                  ))}
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>

      {/* Cards, below md. */}
      <ul className="space-y-2 md:hidden">
        {eachRow((row, drag) => {
          const key = rowKey(row);
          const rest = cardColumns.filter((c) => c !== primary);
          return (
            <li ref={drag?.ref} className={cn(drag?.dragging && 'relative z-10 shadow-lg')}>
              <div
                className={cn(
                  'rounded-lg border bg-card p-3',
                  selection?.selected.has(key) && 'ring-2 ring-primary/40',
                  rowClassName?.(row),
                )}
              >
                <div className="flex items-start gap-2">
                  {drag?.handle}
                  {selection ? (
                    <Checkbox
                      className="mt-0.5"
                      checked={selection.selected.has(key)}
                      onCheckedChange={() => toggleRow(key)}
                      aria-label={labels.selectRow}
                    />
                  ) : null}
                  {/*
                    A div, not a button: the cells hold their own buttons and links (a row's
                    actions), and a button around them is invalid and, when disabled, swallows
                    every click inside it. Like the table's <tr>, the card takes the row click;
                    the heading is the keyboard way in.
                  */}
                  {/* eslint-disable-next-line jsx-a11y/click-events-have-key-events, jsx-a11y/no-static-element-interactions -- the heading button is the keyboard path */}
                  <div
                    onClick={onRowClick ? () => onRowClick(row) : undefined}
                    // `overflow-wrap:anywhere`: a slug or an email is one word, and `break-word` would let it
                    // set the card's minimum width rather than wrap inside it.
                    className={cn(
                      'min-w-0 flex-1 [overflow-wrap:anywhere]',
                      onRowClick && 'cursor-pointer',
                    )}
                  >
                    {onRowClick ? (
                      <button
                        type="button"
                        onClick={(e) => {
                          e.stopPropagation();
                          onRowClick(row);
                        }}
                        className="block w-full rounded text-left font-medium focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
                      >
                        {primary?.cell(row)}
                      </button>
                    ) : (
                      <div className="font-medium">{primary?.cell(row)}</div>
                    )}
                    <dl className="mt-2 grid grid-cols-[fit-content(45%)_minmax(0,1fr)] gap-x-3 gap-y-1 text-sm">
                      {rest.map((column) => (
                        <div key={column.id} className="contents">
                          <dt className="text-muted-foreground">
                            {column.srHeader ?? column.header}
                          </dt>
                          <dd className="min-w-0">{column.cell(row)}</dd>
                        </div>
                      ))}
                    </dl>
                  </div>
                </div>
              </div>
            </li>
          );
        })}
      </ul>
    </div>
  );
}

type Drag = ReturnType<typeof useSortableItem>;

function Draggable({
  children,
  ...item
}: {
  id: string;
  index: number;
  label: string;
  children: (drag: Drag) => React.ReactNode;
}) {
  return <>{children(useSortableItem(item))}</>;
}

function LoadingRows({ columns, label }: { columns: number; label: string }) {
  return (
    // `role="status"` explicitly: `aria-live` alone does not confer the role, so a screen
    // reader gets the announcement but assistive tooling cannot find the region.
    <div className="rounded-lg border p-3" role="status" aria-busy="true">
      <span className="sr-only">{label}</span>
      {Array.from({ length: 5 }, (_, row) => (
        <div key={row} className="flex gap-3 py-2.5">
          {Array.from({ length: columns }, (_, cell) => (
            <Skeleton key={cell} className="h-4 flex-1" />
          ))}
        </div>
      ))}
    </div>
  );
}
