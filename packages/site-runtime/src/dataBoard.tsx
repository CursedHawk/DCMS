import { useContext, useEffect, useRef, useState, type ReactNode } from 'react';
import { DataClientContext, DataError, useSignInGeneration } from './data';
import type { ViewField, ViewFilter, ViewSort } from './views';

/**
 * An app's records as cards, a column per option of a choice field: how the data table shows a view
 * that names one. A card moved to another column saves that choice, as the ordinary update of the
 * record the public API judges: it is refused where the visitor may not make it, or where the
 * record changed meanwhile. Cards stand in the view's order; nothing about their place is stored.
 *
 * Dragging is the browser's own, so sites carry no library for it, and every card has the same
 * move in a select: for touch, for the keyboard, and for anyone who would rather not drag.
 */

type Row = Record<string, unknown>;
type Column = { value: string | null; label: string; color?: string | null };
type Loaded = { items: Row[]; total: number; capped: boolean } | { status: number };

/** Each column is a query of its own; the app's configuration holds the same line. */
export const MAX_BOARD_COLUMNS = 30;

const keyOf = (value: string | null) => value ?? '';

export function DataBoard({ path, field, required, colors, shown, query, pageSize, onMove, cell }: {
  /** The table's records in the public API. */
  path: string;
  /** The choice field the columns are. */
  field: ViewField;
  required: boolean;
  colors: Readonly<Record<string, string | null | undefined>>;
  /** The view's columns: the first names the card, the rest are its lines. */
  shown: ViewField[];
  query: { search?: string; filter?: ViewFilter; sort: ViewSort[] };
  pageSize: number;
  /** Saves a record's choice, saying itself what went wrong. Absent where this visitor may not. */
  onMove?: (row: Row, value: string | null) => Promise<unknown>;
  cell: (field: ViewField, row: Row, first: boolean) => ReactNode;
}) {
  const client = useContext(DataClientContext);
  const signedInAs = useSignInGeneration();
  const options = field.options ?? [];
  const columns: Column[] = [...options.map((o) => ({ ...o, color: colors[o.value] })), { value: null, label: 'No value' }];
  const lines = shown.filter((f) => f.key !== field.key);
  const [pages, setPages] = useState<Record<string, number>>({});
  const [loaded, setLoaded] = useState<Record<string, Loaded> | null>(null);
  const [round, setRound] = useState(0);
  // Cards moved and not yet read back: shown where they were put, or they would jump back first.
  const [moving, setMoving] = useState<Record<string, { row: Row; to: string | null }>>({});
  const saved = useRef(new Set<string>());
  const [dragged, setDragged] = useState<{ row: Row; from: string | null } | null>(null);
  const [over, setOver] = useState<string | null>(null);

  const asked = JSON.stringify({ query, pages, select: lines.map((f) => f.key), options: options.map((o) => o.value) });
  useEffect(() => {
    let live = true;
    const done = [...saved.current];
    const expand = lines.filter((f) => f.kind === 'reference').map((f) => f.key);
    const read = async (value: string | null): Promise<Loaded> => {
      const here: ViewFilter = value === null
        ? { field: field.key, op: 'nin', value: options.map((o) => o.value) }
        : { field: field.key, op: 'eq', value };
      const body = { ...query, filter: query.filter ? { and: [query.filter, here] } : here, select: lines.map((f) => f.key), expand, pageSize };
      try {
        const got = (await Promise.all(
          Array.from({ length: pages[keyOf(value)] ?? 1 }, (_, i) => client.post(`${path}/query`, { ...body, page: i + 1 })),
        )) as { items: Row[]; total: number; totalCapped?: boolean }[];
        return { items: got.flatMap((p) => p.items), total: got[0]!.total, capped: !!got[0]!.totalCapped };
      } catch (e) {
        return { status: e instanceof DataError ? e.status : 0 };
      }
    };
    void Promise.all(columns.map(async (c) => [keyOf(c.value), await read(c.value)] as const)).then((all) => {
      if (!live) return;
      setLoaded(Object.fromEntries(all));
      done.forEach((id) => saved.current.delete(id));
      setMoving((now) => Object.fromEntries(Object.entries(now).filter(([id]) => !done.includes(id))));
    });
    return () => {
      live = false;
    };
    // By its JSON: a re-render that rebuilds the same question asks nothing again.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [client, path, field.key, asked, pageSize, round, signedInAs]);

  const move = (row: Row, from: string | null, to: string | null) => {
    const id = String(row.id);
    if (!onMove || from === to || moving[id]) return;
    setMoving((now) => ({ ...now, [id]: { row, to } }));
    void onMove(row, to)
      .catch(() => undefined)
      .then(() => {
        saved.current.add(id);
        setRound((n) => n + 1);
      });
  };

  if (!loaded) return <p className="dcms-data-table-state" aria-busy="true">Loading…</p>;
  const failed = Object.values(loaded).find((c) => 'status' in c);
  if (failed && 'status' in failed && Object.values(loaded).every((c) => 'status' in c)) {
    return (
      <p className="dcms-data-table-state dcms-form-error">
        {failed.status === 401 ? 'Sign in to see these records.' : failed.status === 400 ? 'This view cannot be shown any more; choose another.' : 'The records could not be loaded.'}
      </p>
    );
  }
  return (
    <div className="dcms-data-board" role="group" aria-label={`Board by ${field.label}`}>
      {columns.map((column) => {
        const key = keyOf(column.value);
        const state = loaded[key];
        const read = state && 'items' in state ? state : null;
        const arriving = Object.values(moving).filter((m) => m.to === column.value).map((m) => m.row);
        const cards = [...arriving, ...(read?.items ?? []).filter((row) => !moving[String(row.id)])];
        const empties = column.value === null && required;
        // Nothing is without a value where one is required, unless its option was taken away.
        if (empties && cards.length === 0) return null;
        const takes = !!dragged && dragged.from !== column.value && !empties;
        return (
          <section
            key={key}
            aria-label={column.label}
            className={`dcms-data-board-column${takes && over === key ? ' dcms-data-board-over' : ''}`}
            onDragOver={(e) => {
              if (!takes) return;
              e.preventDefault();
              if (over !== key) setOver(key);
            }}
            onDragLeave={(e) => {
              if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOver(null);
            }}
            onDrop={(e) => {
              if (!takes) return;
              e.preventDefault();
              move(dragged.row, dragged.from, column.value);
              setDragged(null);
              setOver(null);
            }}
          >
            <h3>
              {column.color && <span className="dcms-data-board-dot" style={{ backgroundColor: column.color }} aria-hidden="true" />}
              {column.label}
              {read && <span className="dcms-data-table-empty">{` ${read.total}${read.capped ? '+' : ''}`}</span>}
            </h3>
            <ul>
              {!read && <li className="dcms-form-error">Could not be loaded.</li>}
              {cards.map((row) => {
                const busy = !!moving[String(row.id)];
                return (
                  <li
                    key={String(row.id)}
                    className="dcms-data-board-card"
                    aria-busy={busy || undefined}
                    draggable={!!onMove && !busy}
                    onDragStart={(e) => {
                      e.dataTransfer.effectAllowed = 'move';
                      setDragged({ row, from: column.value });
                    }}
                    onDragEnd={() => {
                      setDragged(null);
                      setOver(null);
                    }}
                  >
                    {lines.length === 0 && String(row.id)}
                    {lines.map((f, i) =>
                      i === 0 ? (
                        <strong key={f.key}>{cell(f, row, true)}</strong>
                      ) : (
                        <div key={f.key}>
                          <span className="dcms-data-table-empty">{f.label}:</span> {cell(f, row, false)}
                        </div>
                      ),
                    )}
                    {onMove && (
                      <select
                        aria-label={`Move ${String(row[lines[0]?.key ?? 'id'] ?? row.id)} to`}
                        value={key}
                        disabled={busy}
                        onChange={(e) => move(row, column.value, e.target.value === '' ? null : e.target.value)}
                      >
                        {columns.filter((c) => c.value !== null || !required || column.value === null).map((c) => (
                          <option key={keyOf(c.value)} value={keyOf(c.value)}>
                            {c.label}
                          </option>
                        ))}
                      </select>
                    )}
                  </li>
                );
              })}
            </ul>
            {read && read.items.length >= pageSize * (pages[key] ?? 1) && (
              <button type="button" className="dcms-button dcms-button-ghost dcms-button-sm" onClick={() => setPages({ ...pages, [key]: (pages[key] ?? 1) + 1 })}>
                Show more
              </button>
            )}
          </section>
        );
      })}
    </div>
  );
}
