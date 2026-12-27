import { useEffect, useRef, useState, type ReactNode } from 'react';
import { arrayMove, toast, useConfirm } from '@dcms/ui';
import { usePluginT } from '@dcms/plugin-ui';
import { AccessDialog } from '../AccessTab';
import { ConfirmDialog } from '../ConfirmDialog';
import {
  useApplyChanges,
  useLayout,
  useMoveTables,
  usePublished,
  type AppConfig,
  type AppState,
  type ChangeOperation,
  type ChoiceSetDef,
  type ConfigChange,
  type ConfigIssue,
  type FieldDef,
  type FieldType,
  type IndexDef,
  type Positions,
  type RelationshipDef,
  type TableDef,
  type ViewDef,
} from '../api';
import { ChoiceSetDialog, FieldDialog, FormPanel, IndexDialog, RelationshipDialog, TableDialog, ViewDialog } from './dialogs';
import { inverseOf, untouched } from './undo';

export type Editing =
  // A new table dropped on the diagram: its id, and where it and the tables around it stand.
  | { kind: 'table'; table?: TableDef; placed?: { id: string; positions: Positions } }
  | { kind: 'field'; table: TableDef; field?: FieldDef; initial?: { type: FieldType; choiceSet?: ChoiceSetDef } }
  | { kind: 'index'; table: TableDef; index?: IndexDef }
  | { kind: 'view'; table: TableDef; view?: ViewDef }
  | { kind: 'relationship'; relationship?: RelationshipDef; initial?: { source: string; target?: string } }
  | { kind: 'choiceSet'; set?: ChoiceSetDef }
  | { kind: 'access'; table: TableDef };

type Deleting = { type: ChangeOperation['type']; id: string; name: string };

/** One thing of mine that can be taken back: a change to the draft, or tables moved from these places. */
type Step = { kind: 'model'; before: AppConfig; changes: ConfigChange[] } | { kind: 'layout'; positions: Positions };

const MAX_STEPS = 50;

/**
 * Editing an app's data model, for the list and the diagram alike: the form that is open, what is
 * being deleted, and undo. Each change goes to the shared draft at once; undo is another change,
 * and leaves alone whatever somebody else has worked on since.
 */
export function useModelEditor(slug: string, config: AppConfig | null, state: AppState | undefined, editable: boolean) {
  const { t } = usePluginT();
  const confirm = useConfirm();
  const apply = useApplyChanges(slug);
  const { mutate: moveTables } = useMoveTables(slug);
  const positions = useLayout(slug).data;
  // What is live, for "copy values from" when a new field or lookup replaces a live field.
  const live = usePublished(slug).data?.config ?? null;
  const [editing, setEditing] = useState<Editing | null>(null);
  const [deleting, setDeleting] = useState<Deleting | null>(null);
  const [issues, setIssues] = useState<ConfigIssue[]>([]);
  /** The table I made last: the diagram selects it. */
  const [made, setMade] = useState<string | null>(null);

  const typed = useRef(false);
  /** The configuration the open form was filled in from. */
  const basis = useRef<AppConfig | null>(null);
  const edit = (next: Editing | null) => {
    typed.current = false;
    basis.current = config;
    setEditing(next);
  };
  /** Whether the open form may go: it may when nothing was typed in it, or its loss is agreed to. */
  const leave = async () =>
    !editing || !typed.current || confirm({ title: t('diagram.leaveTitle'), description: t('diagram.leaveHint'), confirmLabel: t('diagram.leave') });

  // ---------------------------------------------------------------- undo

  const [past, setPast] = useState<Step[]>([]);
  const [future, setFuture] = useState<Step[]>([]);
  const remember = (step: Step) => {
    setPast((steps) => [...steps, step].slice(-MAX_STEPS));
    setFuture([]);
  };
  // What was published, thrown away or rolled back is no longer a step of this draft.
  const hasDraft = !!state?.draft;
  const drafted = useRef(hasDraft);
  useEffect(() => {
    if (drafted.current && !hasDraft) {
      setPast([]);
      setFuture([]);
    }
    drafted.current = hasDraft;
  }, [hasDraft]);

  const run = async (operations: ChangeOperation[], from?: AppConfig | null) => {
    const { before, changes, issues: found } = await apply.mutateAsync({ operations, basis: from ?? undefined });
    setIssues(found);
    return { kind: 'model' as const, before, changes };
  };

  const [stepping, setStepping] = useState(false);
  const step = async (from: Step[], setFrom: typeof setPast, setTo: typeof setPast) => {
    const last = from.at(-1);
    if (!last || stepping || apply.isPending || !config) return;
    const take = () => setFrom((steps) => steps.filter((s) => s !== last));
    if (last.kind === 'layout') {
      take();
      const now = Object.fromEntries(Object.entries(positions ?? {}).filter(([id]) => id in last.positions));
      setTo((steps) => [...steps, { kind: 'layout', positions: now }]);
      moveTables(last.positions);
      return;
    }
    const operations = untouched(config, last.changes) ? inverseOf(last.before, last.changes) : null;
    if (!operations) {
      take();
      toast.error(t('diagram.undoChanged'));
      return;
    }
    if (!(await leave())) return;
    edit(null);
    setStepping(true);
    try {
      const undone = await run(operations);
      take();
      setTo((steps) => [...steps, undone]);
    } catch (error) {
      // Refused for what it is, it always would be; a conflict only means looking again.
      if ((error as { status?: number }).status !== 409) take();
    } finally {
      setStepping(false);
    }
  };

  // ---------------------------------------------------------------- changes

  /** `from`: the configuration the change was decided on. */
  const save = async (operations: ChangeOperation[], from: AppConfig | null) => {
    const placed = editing?.kind === 'table' ? editing.placed : undefined;
    try {
      if (placed) moveTables(placed.positions);
      const done = await run(operations, from);
      if (done.changes.length > 0) remember(done);
      setMade(done.changes.find((c) => c.op === 'create' && c.resourceType === 'table')?.resourceId ?? null);
      edit(null);
      return true;
    } catch {
      // Said by the mutation; the form stays, with what was typed.
      return false;
    }
  };

  // The order just dropped, shown until the server has answered; its own again if it refused.
  const [moved, setMoved] = useState<{ table: string; order: string[] } | null>(null);
  const fieldsOf = (table: TableDef) =>
    moved?.table === table.id
      ? moved.order.map((id) => table.fields.find((f) => f.id === id)).filter((f) => f !== undefined)
      : table.fields;
  const moveField = (table: TableDef, from: number, to: number) => {
    if (apply.isPending) return false;
    const fieldOrder = arrayMove(table.fields.map((f) => f.id), from, to);
    setMoved({ table: table.id, order: fieldOrder });
    void run([{ op: 'update', type: 'table', target: table.id, value: { fieldOrder } }])
      .then((done) => { if (done.changes.length > 0) remember(done); }, () => undefined)
      .finally(() => setMoved(null));
  };

  // ---------------------------------------------------------------- what is open

  const common = { pending: apply.isPending, onCancel: () => edit(null), onSave: (operations: ChangeOperation[]) => void save(operations, basis.current) };
  let form: ReactNode = null;
  switch (editing?.kind) {
    case 'table':
      form = <TableDialog table={editing.table} id={editing.placed?.id} {...common} />;
      break;
    case 'field':
      form = config && <FieldDialog table={editing.table} field={editing.field} initial={editing.initial} choiceSets={config.choiceSets} liveTables={live?.tables} {...common} />;
      break;
    case 'index':
      form = <IndexDialog table={editing.table} index={editing.index} {...common} />;
      break;
    case 'view':
      form = config && <ViewDialog table={editing.table} view={editing.view} relationships={config.relationships} {...common} />;
      break;
    case 'relationship':
      form = config && (
        <RelationshipDialog relationship={editing.relationship} initial={editing.initial} relationships={config.relationships}
          isLive={live?.relationships.some((r) => r.id === editing.relationship?.id) ?? false} tables={config.tables} liveTables={live?.tables} {...common} />
      );
      break;
    case 'choiceSet':
      form = <ChoiceSetDialog set={editing.set} {...common} />;
      break;
    case 'access':
      form = config && <AccessDialog table={editing.table} config={config} {...common} />;
      break;
  }

  const existing = (() => {
    switch (editing?.kind) {
      case 'table': return editing.table;
      case 'field': return editing.field && { id: editing.field.id, apiName: `${editing.table.apiName}.${editing.field.apiName}` };
      case 'index': return editing.index && { id: editing.index.id, apiName: `${editing.table.apiName}.${editing.index.apiName}` };
      case 'view': return editing.view && { id: editing.view.id, apiName: `${editing.table.apiName}.${editing.view.apiName}` };
      case 'relationship': return editing.relationship;
      case 'choiceSet': return editing.set;
      default: return undefined;
    }
  })();
  const askDelete = (type: ChangeOperation['type'], id: string, name: string) => setDeleting({ type, id, name });

  /** A form's state is its own: another thing to edit is another form. */
  const formKey = editing ? `${editing.kind}:${existing?.id ?? JSON.stringify([
    'table' in editing ? editing.table?.id : null, 'initial' in editing ? editing.initial : null, 'placed' in editing ? editing.placed?.id : null])}` : '';

  return {
    config, live, positions, editable, issues, made, editing, edit, leave, save, askDelete, moveTables, remember, fieldsOf, moveField,
    pending: apply.isPending,
    /** The open form over the page, as the list shows it. */
    dialog: form && <div key={formKey}>{form}</div>,
    /** The open form as a part of the page, for the diagram's panel. */
    panel: form && (
      <FormPanel.Provider key={formKey} value={{
        onEdit: () => { typed.current = true; },
        onDelete: existing && editing && editing.kind !== 'access' ? () => askDelete(editing.kind, existing.id, existing.apiName) : undefined,
      }}>
        {form}
      </FormPanel.Provider>
    ),
    confirmDelete: (
      <ConfirmDialog
        open={deleting !== null}
        onOpenChange={(open) => !open && setDeleting(null)}
        title={t('model.deleteTitle', { name: deleting?.name })}
        description={(
          <>
            {t('model.deleteHint')}
            {deleting && config ? <Along config={config} deleting={deleting} /> : null}
          </>
        )}
        confirmLabel={t('actions.delete')}
        pending={apply.isPending}
        onConfirm={() => deleting && void save([{ op: 'delete', type: deleting.type, target: deleting.id }], config).then((done) => done && setDeleting(null))}
      />
    ),
    canUndo: past.length > 0 && !stepping,
    canRedo: future.length > 0 && !stepping,
    undo: () => void step(past, setPast, setFuture),
    redo: () => void step(future, setFuture, setPast),
  };
}

export type ModelEditor = ReturnType<typeof useModelEditor>;

/** What goes with a deleted table: its relationships and views, by name. */
function Along({ config, deleting }: { config: AppConfig; deleting: Deleting }) {
  const { t } = usePluginT();
  if (deleting.type !== 'table') return null;
  const relationships = config.relationships.filter((r) => r.sourceTableId === deleting.id || r.targetTableId === deleting.id);
  const views = config.views.filter((v) => v.tableId === deleting.id);
  return (
    <>
      {relationships.length > 0 ? <span className="mt-2 block">{t('diagram.alsoRelationships', { names: relationships.map((r) => r.displayName ?? r.apiName).join(', ') })}</span> : null}
      {views.length > 0 ? <span className="mt-2 block">{t('diagram.alsoViews', { names: views.map((v) => v.displayName).join(', ') })}</span> : null}
    </>
  );
}
