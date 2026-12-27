import type { ReactNode } from 'react';
import { ArrowDown, ArrowUp, Pencil, Trash2 } from 'lucide-react';
import { Badge, Button, SortableList } from '@dcms/ui';
import { usePluginT } from '@dcms/plugin-ui';
import type { RelationshipDef, TableDef } from '../../api';
import { RelationshipSentence } from '../dialogs';
import { ChoiceSets, Item, Muted, Section, TableParts } from '../ModelTab';
import type { ModelEditor } from '../useModelEditor';
import { issuesOf } from './graph';

/** Beside the diagram: the form that is open, else what is selected and everything about it. */
export function Panel({ editor, table, relationship, onSelectRelationship }: {
  editor: ModelEditor;
  table: TableDef | null;
  relationship: RelationshipDef | null;
  onSelectRelationship: (id: string) => void;
}) {
  const { t } = usePluginT();
  return (
    <aside aria-label={t('diagram.panel')} className="flex min-h-0 flex-col border-t lg:border-l lg:border-t-0">
      {editor.panel ?? (
        <div className="min-h-0 flex-1 space-y-5 overflow-y-auto p-3">
          {relationship ? <Relationship editor={editor} relationship={relationship} />
            : table ? <Table editor={editor} table={table} onSelectRelationship={onSelectRelationship} />
            : (
              <>
                <p className="text-sm text-muted-foreground">{t(editor.editable ? 'diagram.hint' : 'diagram.readOnlyHint')}</p>
                <ChoiceSets editor={editor} />
              </>
            )}
        </div>
      )}
    </aside>
  );
}

function Heading({ title, detail, children }: { title: string; detail: string; children?: ReactNode }) {
  return (
    <div className="flex items-start gap-1">
      <div className="min-w-0 flex-1">
        <h3 className="truncate font-semibold">{title}</h3>
        <p className="truncate font-mono text-xs text-muted-foreground">{detail}</p>
      </div>
      {children}
    </div>
  );
}

function Table({ editor, table, onSelectRelationship }: { editor: ModelEditor; table: TableDef; onSelectRelationship: (id: string) => void }) {
  const { t } = usePluginT();
  const { config, editable } = editor;
  const fields = editor.fieldsOf(table);
  const issues = issuesOf(table, editor.issues);
  const nameOf = (id: string) => config?.tables.find((x) => x.id === id)?.displayName ?? id;
  const relationships = config?.relationships.filter((r) => r.sourceTableId === table.id || r.targetTableId === table.id) ?? [];
  return (
    <>
      <Heading title={table.displayName} detail={table.apiName}>
        {editable ? (
          <>
            <Button variant="ghost" size="icon" aria-label={t('model.editTable')} onClick={() => editor.edit({ kind: 'table', table })}><Pencil className="size-4" /></Button>
            <Button variant="ghost" size="icon" aria-label={t('diagram.deleteTable')} onClick={() => editor.askDelete('table', table.id, table.apiName)}><Trash2 className="size-4" /></Button>
          </>
        ) : null}
      </Heading>
      {!table.enabled || table.system ? (
        <div className="flex gap-1">
          {!table.enabled ? <Badge tone="outline">{t('model.disabled')}</Badge> : null}
          {table.system ? <Badge tone="secondary">{t('model.system')}</Badge> : null}
        </div>
      ) : null}
      {table.description ? <p className="text-sm text-muted-foreground">{table.description}</p> : null}
      {issues.length > 0 ? (
        <ul className="space-y-1 rounded-md border border-destructive/40 p-2 text-xs">
          {issues.map((i) => <li key={`${i.code}:${i.path}`}><span className="font-mono">{i.path}</span>: {i.message}</li>)}
        </ul>
      ) : null}

      <Section title={t('diagram.fields')} onAdd={editable ? () => editor.edit({ kind: 'field', table }) : undefined}>
        {fields.length === 0 ? <Muted>{t('model.noFields')}</Muted> : (
          <SortableList items={fields} getId={(f) => f.id} getLabel={(f) => f.displayName} disabled={!editable || fields.length < 2}
            onMove={(from, to) => editor.moveField(table, from, to)} className="divide-y" itemClassName="flex items-center gap-1 px-1 py-1 text-sm">
            {(f, handle, i) => (
              <>
                {editable ? handle : null}
                <button type="button" disabled={!editable} onClick={() => editor.edit({ kind: 'field', table, field: f })}
                  className="min-w-0 flex-1 rounded px-1 text-left enabled:hover:underline">
                  <span className="block truncate">{f.displayName}{f.required ? ' *' : ''}</span>
                  <span className="block truncate text-2xs text-muted-foreground">{t(`types.${f.type}`)}</span>
                </button>
                {editable ? (
                  <>
                    <Button variant="ghost" size="icon" className="size-7" aria-label={t('model.moveUp', { name: f.displayName })} disabled={editor.pending || i === 0}
                      onClick={() => editor.moveField(table, i, i - 1)}><ArrowUp className="size-3.5" /></Button>
                    <Button variant="ghost" size="icon" className="size-7" aria-label={t('model.moveDown', { name: f.displayName })} disabled={editor.pending || i === fields.length - 1}
                      onClick={() => editor.moveField(table, i, i + 1)}><ArrowDown className="size-3.5" /></Button>
                  </>
                ) : null}
              </>
            )}
          </SortableList>
        )}
      </Section>

      <Section title={t('model.relationships')} onAdd={editable ? () => editor.edit({ kind: 'relationship', initial: { source: table.id } }) : undefined}>
        {relationships.length === 0 ? <Muted>{t('model.noRelationships')}</Muted> : relationships.map((r) => (
          <button key={r.id} type="button" onClick={() => onSelectRelationship(r.id)} className="block w-full px-3 py-2 text-left text-sm hover:bg-muted">
            <span className="block truncate font-medium">{r.displayName ?? r.apiName}</span>
            <span className="block truncate text-xs text-muted-foreground">{nameOf(r.sourceTableId)} → {nameOf(r.targetTableId)} · {t(`kinds.rel.${r.kind}`)}</span>
          </button>
        ))}
      </Section>

      <TableParts table={table} editor={editor} />
    </>
  );
}

/** For who may look and not change: the one that may gets the form. */
function Relationship({ editor, relationship: r }: { editor: ModelEditor; relationship: RelationshipDef }) {
  const { t } = usePluginT();
  const table = (id: string) => editor.config?.tables.find((x) => x.id === id);
  return (
    <>
      <Heading title={r.displayName ?? r.apiName} detail={r.apiName}>
        {editor.editable ? (
          <Button variant="ghost" size="icon" aria-label={t('model.editRelationship')} onClick={() => editor.edit({ kind: 'relationship', relationship: r })}><Pencil className="size-4" /></Button>
        ) : null}
      </Heading>
      <RelationshipSentence kind={r.kind} source={table(r.sourceTableId)} target={table(r.targetTableId)} />
      <div className="divide-y rounded-md border">
        <Item title={t(`kinds.rel.${r.kind}`)} detail={r.required ? t('flags.required') : undefined} />
        {r.kind !== 'manyToMany' ? <Item title={t(`onDelete.${r.onDelete}`)} detail={t('form.onDelete')} /> : null}
        {r.inverseApiName ? <Item title={r.inverseApiName} detail={t('form.inverseName')} /> : null}
      </div>
    </>
  );
}
