import { lazy, Suspense, useEffect, useMemo, useState, type ReactNode } from 'react';
import { ArrowDown, ArrowUp, Pencil, Plus, Redo2, Trash2, Undo2 } from 'lucide-react';
import { Badge, Button, CenteredSpinner, DataTable, EmptyState, type Column } from '@dcms/ui';
import { usePluginT } from '@dcms/plugin-ui';
import type { AppConfig, FieldDef, TableDef } from '../api';
import type { ModelEditor } from './useModelEditor';

// The diagram brings its library with it: only for who opens it.
const Diagram = lazy(() => import('./diagram/Diagram'));

const VIEW_KEY = 'dcms.dynamic-apps.model-view';

/** The view chosen last in this browser; until one is, the diagram where there is room for it. */
function initialView(): 'diagram' | 'list' {
  const kept = localStorage.getItem(VIEW_KEY);
  if (kept === 'diagram' || kept === 'list') return kept;
  return window.matchMedia('(min-width: 1024px)').matches ? 'diagram' : 'list';
}

/** The data model as the draft (or, before one is opened, the live app) has it: as a diagram or a list. */
export function ModelTab({ slug, appName, editor, onSelect }: { slug: string; appName: string; editor: ModelEditor; onSelect: (id: string | null) => void }) {
  const { t } = usePluginT();
  const [view, setView] = useState(initialView);
  const [selected, setSelected] = useState<string | null>(null);
  const { config } = editor;
  const choose = async (next: typeof view) => {
    if (next === view || !(await editor.leave())) return;
    editor.edit(null);
    localStorage.setItem(VIEW_KEY, next);
    setView(next);
  };
  const select = (id: string | null) => {
    setSelected(id);
    onSelect(id);
  };

  if (!config || config.tables.length === 0) {
    return (
      <div className="space-y-6 pt-2">
        <EmptyState
          title={t('model.emptyTitle')}
          description={t('model.emptyHint')}
          action={editor.editable ? <Button onClick={() => editor.edit({ kind: 'table' })}><Plus className="size-4" /> {t('model.newTable')}</Button> : undefined}
        />
        {editor.dialog}
      </div>
    );
  }

  const views = (
    <div role="group" aria-label={t('diagram.view')} className="inline-flex rounded-md border p-0.5">
      {(['diagram', 'list'] as const).map((v) => (
        <Button key={v} variant={v === view ? 'secondary' : 'ghost'} size="sm" className="h-7" aria-pressed={v === view} onClick={() => void choose(v)}>
          {t(`diagram.views.${v}`)}
        </Button>
      ))}
    </div>
  );

  return (
    <div className="pt-2">
      {view === 'diagram' ? (
        <Suspense fallback={<CenteredSpinner />}>
          <Diagram slug={slug} appName={appName} config={config} editor={editor} selected={selected} onSelect={select} leading={views} />
        </Suspense>
      ) : (
        <>
          <div className="mb-4 flex flex-wrap items-center gap-2">
            {views}
            {editor.editable ? <UndoButtons editor={editor} /> : null}
          </div>
          <ModelList config={config} editor={editor} selected={selected} onSelect={select} />
          {editor.dialog}
        </>
      )}
      {editor.confirmDelete}
    </div>
  );
}

/** Undo and redo, with their keys: Ctrl/⌘+Z, and with Shift (or Ctrl+Y) forward again. */
export function UndoButtons({ editor }: { editor: ModelEditor }) {
  const { t } = usePluginT();
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (!(e.ctrlKey || e.metaKey) || e.altKey || e.defaultPrevented) return;
      const key = e.key.toLowerCase();
      const forward = key === 'y' || (key === 'z' && e.shiftKey);
      if (key !== 'z' && !forward) return;
      // A field has an undo of its own, and nothing changes behind an open dialog.
      const typing = e.target instanceof Element && e.target.closest('input, textarea, select, [contenteditable="true"]');
      if (typing || document.querySelector('[role="dialog"]')) return;
      e.preventDefault();
      (forward ? editor.redo : editor.undo)();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  });
  return (
    <div className="flex">
      <Button variant="ghost" size="icon" aria-label={t('diagram.undo')} title={t('diagram.undo')} disabled={!editor.canUndo} onClick={editor.undo}><Undo2 className="size-4" /></Button>
      <Button variant="ghost" size="icon" aria-label={t('diagram.redo')} title={t('diagram.redo')} disabled={!editor.canRedo} onClick={editor.redo}><Redo2 className="size-4" /></Button>
    </div>
  );
}

/** Tables on the left, what hangs off the selected one on the right. */
function ModelList({ config, editor, selected, onSelect }: { config: AppConfig; editor: ModelEditor; selected: string | null; onSelect: (id: string | null) => void }) {
  const { t } = usePluginT();
  const { editable } = editor;
  const tables = config.tables;
  const table = tables.find((x) => x.id === selected) ?? tables[0] ?? null;
  // The first table is shown before any is picked, and what is shown is what the assistant hears of.
  useEffect(() => {
    if (table && table.id !== selected) onSelect(table.id);
  });
  const tableName = (id: string) => tables.find((x) => x.id === id)?.apiName ?? id;
  const choiceName = (id?: string) => config.choiceSets.find((c) => c.id === id)?.apiName;
  const fields = table ? editor.fieldsOf(table) : [];

  const fieldColumns = useMemo<Column<FieldDef>[]>(() => [
    {
      id: 'name',
      header: t('fields.name'),
      primary: true,
      cell: (f) => (
        <div>
          <div className="font-medium">{f.displayName}</div>
          <div className="font-mono text-xs text-muted-foreground">{f.apiName}</div>
        </div>
      ),
    },
    {
      id: 'type',
      header: t('fields.type'),
      cell: (f) => (
        <span>
          {t(`types.${f.type}`)}
          {f.choiceSetId ? <span className="text-muted-foreground"> ({choiceName(f.choiceSetId)})</span> : null}
        </span>
      ),
    },
    {
      id: 'flags',
      header: t('fields.flags'),
      cell: (f) => (
        <div className="flex flex-wrap gap-1">
          {f.id === table?.primaryFieldId ? <Badge tone="secondary">{t('flags.primary')}</Badge> : null}
          {f.required ? <Badge tone="outline">{t('flags.required')}</Badge> : null}
          {f.unique ? <Badge tone="outline">{t('flags.unique')}</Badge> : null}
          {f.readOnly ? <Badge tone="outline">{t('flags.readOnly')}</Badge> : null}
          {f.hiddenFromPublic ? <Badge tone="outline">{t('flags.hidden')}</Badge> : null}
          {f.deprecated ? <Badge tone="outline">{t('flags.deprecated')}</Badge> : null}
        </div>
      ),
    },
    {
      id: 'actions',
      header: '',
      align: 'right',
      hideOnCard: true,
      cell: (f) => editable && table ? (
        <div className="flex justify-end gap-1">
          <Button variant="ghost" size="icon" aria-label={t('model.moveUp', { name: f.displayName })} disabled={editor.pending || fields[0]?.id === f.id}
            onClick={() => editor.moveField(table, fields.indexOf(f), fields.indexOf(f) - 1)}>
            <ArrowUp className="size-4" />
          </Button>
          <Button variant="ghost" size="icon" aria-label={t('model.moveDown', { name: f.displayName })} disabled={editor.pending || fields.at(-1)?.id === f.id}
            onClick={() => editor.moveField(table, fields.indexOf(f), fields.indexOf(f) + 1)}>
            <ArrowDown className="size-4" />
          </Button>
          <Button variant="ghost" size="icon" aria-label={t('actions.edit')} onClick={() => editor.edit({ kind: 'field', table, field: f })}>
            <Pencil className="size-4" />
          </Button>
          <Button variant="ghost" size="icon" aria-label={t('actions.delete')}
            onClick={() => editor.askDelete('field', f.id, `${table.apiName}.${f.apiName}`)}>
            <Trash2 className="size-4" />
          </Button>
        </div>
      ) : null,
    },
  ], [t, table, editable, config, fields, editor.pending]); // eslint-disable-line react-hooks/exhaustive-deps

  const relationships = config.relationships;

  return (
    <div className="grid grid-cols-1 gap-6 lg:grid-cols-[14rem_minmax(0,1fr)]">
      <nav aria-label={t('model.tables')} className="space-y-1">
        <div className="flex items-center justify-between px-1 pb-1">
          <h3 className="text-sm font-semibold">{t('model.tables')}</h3>
          {editable ? (
            <Button variant="ghost" size="icon" aria-label={t('model.newTable')} onClick={() => editor.edit({ kind: 'table' })}>
              <Plus className="size-4" />
            </Button>
          ) : null}
        </div>
        {tables.map((x) => (
          <button
            key={x.id}
            type="button"
            onClick={() => onSelect(x.id)}
            aria-current={x.id === table?.id ? 'true' : undefined}
            className={`w-full rounded-md px-2 py-1.5 text-left text-sm hover:bg-muted ${x.id === table?.id ? 'bg-muted font-medium' : ''}`}
          >
            <div>{x.pluralName ?? x.displayName}</div>
            <div className="font-mono text-xs text-muted-foreground">{x.apiName} · {x.fields.length}</div>
          </button>
        ))}
      </nav>

      {table ? (
        <div className="min-w-0 space-y-6">
          <section className="space-y-2">
            <div className="flex flex-wrap items-center gap-2">
              <h3 className="text-lg font-semibold">{table.displayName}</h3>
              <span className="font-mono text-sm text-muted-foreground">{table.apiName}</span>
              {!table.enabled ? <Badge tone="outline">{t('model.disabled')}</Badge> : null}
              {table.system ? <Badge tone="secondary">{t('model.system')}</Badge> : null}
              {editable ? (
                <div className="ml-auto flex gap-2">
                  <Button variant="outline" size="sm" onClick={() => editor.edit({ kind: 'table', table })}>
                    <Pencil className="size-4" /> {t('actions.edit')}
                  </Button>
                  <Button variant="outline" size="sm"
                    onClick={() => editor.askDelete('table', table.id, table.apiName)}>
                    <Trash2 className="size-4" /> {t('actions.delete')}
                  </Button>
                  <Button size="sm" onClick={() => editor.edit({ kind: 'field', table })}>
                    <Plus className="size-4" /> {t('model.newField')}
                  </Button>
                </div>
              ) : null}
            </div>
            {table.description ? <p className="text-sm text-muted-foreground">{table.description}</p> : null}
            <DataTable rows={fields} columns={fieldColumns} rowKey={(f) => f.id} empty={t('model.noFields')}
              reorder={editable && fields.length > 1 ? { onMove: (from, to) => editor.moveField(table, from, to), label: (f) => f.displayName } : undefined} />
          </section>

          <TableParts table={table} editor={editor} />
        </div>
      ) : null}

      <div className="space-y-6 lg:col-span-2">
        <Section title={t('model.relationships')} onAdd={editable ? () => editor.edit({ kind: 'relationship' }) : undefined}>
          {relationships.length === 0 ? <Muted>{t('model.noRelationships')}</Muted> : relationships.map((r) => (
            <Item key={r.id}
              title={`${tableName(r.sourceTableId)}.${r.apiName} → ${tableName(r.targetTableId)}`}
              detail={`${t(`kinds.rel.${r.kind}`)}${r.inverseApiName ? ` · ${tableName(r.targetTableId)}.${r.inverseApiName}` : ''}${r.required ? ` · ${t('flags.required')}` : ''} · ${t(`onDelete.${r.onDelete}`)}`}
              onEdit={editable ? () => editor.edit({ kind: 'relationship', relationship: r }) : undefined}
              onDelete={editable ? () => editor.askDelete('relationship', r.id, `${tableName(r.sourceTableId)}.${r.apiName}`) : undefined}
            />
          ))}
        </Section>

        <ChoiceSets editor={editor} />
      </div>
    </div>
  );
}

/** A table's indexes and views. */
export function TableParts({ table, editor }: { table: TableDef; editor: ModelEditor }) {
  const { t } = usePluginT();
  const { editable } = editor;
  const views = editor.config?.views.filter((v) => v.tableId === table.id) ?? [];
  return (
    <>
      <Section title={t('model.indexes')} onAdd={editable ? () => editor.edit({ kind: 'index', table }) : undefined}>
        {table.indexes.length === 0 ? <Muted>{t('model.noIndexes')}</Muted> : table.indexes.map((index) => (
          <Item key={index.id}
            title={index.apiName}
            detail={`${index.fieldIds.map((id) => table.fields.find((f) => f.id === id)?.apiName ?? id).join(', ')}${index.unique ? ` · ${t('flags.unique')}` : ''}`}
            onEdit={editable ? () => editor.edit({ kind: 'index', table, index }) : undefined}
            onDelete={editable ? () => editor.askDelete('index', index.id, `${table.apiName}.${index.apiName}`) : undefined}
          />
        ))}
      </Section>

      <Section title={t('model.views')} onAdd={editable ? () => editor.edit({ kind: 'view', table }) : undefined}>
        {views.length === 0 ? <Muted>{t('model.noViews')}</Muted> : views.map((view) => (
          <Item key={view.id}
            title={`${view.displayName}${view.isDefault ? ` · ${t('model.defaultView')}` : ''}`}
            detail={view.apiName}
            onEdit={editable ? () => editor.edit({ kind: 'view', table, view }) : undefined}
            onDelete={editable ? () => editor.askDelete('view', view.id, `${table.apiName}.${view.apiName}`) : undefined}
          />
        ))}
      </Section>
    </>
  );
}

export function ChoiceSets({ editor }: { editor: ModelEditor }) {
  const { t } = usePluginT();
  const { editable } = editor;
  const sets = editor.config?.choiceSets ?? [];
  return (
    <Section title={t('model.choiceSets')} onAdd={editable ? () => editor.edit({ kind: 'choiceSet' }) : undefined}>
      {sets.length === 0 ? <Muted>{t('model.noChoiceSets')}</Muted> : sets.map((c) => (
        <Item key={c.id}
          title={`${c.displayName} (${c.apiName})`}
          detail={c.options.map((o) => o.label).join(', ')}
          onEdit={editable ? () => editor.edit({ kind: 'choiceSet', set: c }) : undefined}
          onDelete={editable ? () => editor.askDelete('choiceSet', c.id, c.apiName) : undefined}
        />
      ))}
    </Section>
  );
}

export function Section({ title, onAdd, children }: { title: string; onAdd?: () => void; children: ReactNode }) {
  const { t } = usePluginT();
  return (
    <section className="space-y-2">
      <div className="flex items-center justify-between">
        <h3 className="text-sm font-semibold">{title}</h3>
        {onAdd ? (
          <Button variant="outline" size="sm" onClick={onAdd}>
            <Plus className="size-4" /> {t('actions.add')}
          </Button>
        ) : null}
      </div>
      <div className="divide-y rounded-md border">{children}</div>
    </section>
  );
}

export function Item({ title, detail, onEdit, onDelete }: { title: string; detail?: string; onEdit?: () => void; onDelete?: () => void }) {
  const { t } = usePluginT();
  return (
    <div className="flex items-center gap-2 px-3 py-2 text-sm">
      <div className="min-w-0 flex-1">
        <div className="truncate font-medium">{title}</div>
        {detail ? <div className="truncate text-xs text-muted-foreground">{detail}</div> : null}
      </div>
      {onEdit ? (
        <Button variant="ghost" size="icon" aria-label={t('actions.edit')} onClick={onEdit}><Pencil className="size-4" /></Button>
      ) : null}
      {onDelete ? (
        <Button variant="ghost" size="icon" aria-label={t('actions.delete')} onClick={onDelete}><Trash2 className="size-4" /></Button>
      ) : null}
    </div>
  );
}

export function Muted({ children }: { children: ReactNode }) {
  return <p className="px-3 py-2 text-sm text-muted-foreground">{children}</p>;
}
