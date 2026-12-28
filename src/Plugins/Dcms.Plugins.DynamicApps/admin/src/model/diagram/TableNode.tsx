import { memo } from 'react';
import { AlertTriangle, Globe, KeyRound, Zap } from 'lucide-react';
import { Badge, cn } from '@dcms/ui';
import { usePluginT } from '@dcms/plugin-ui';
import { Handle, Position, useConnection, type Node, type NodeProps } from '@xyflow/react';
import type { ConfigIssue, FieldDef, TableDef } from '../../api';
import { useFar } from './far';
import type { TableState } from './graph';
import { HEAD_HEIGHT, nameSize, ROW_HEIGHT, SHOWN_FIELDS } from './layout';

export type TableNodeType = Node<{
  table: TableDef;
  fields: FieldDef[];
  state: TableState;
  issues: ConfigIssue[];
  expanded: boolean;
  /** Something that can be dropped on it is over it. */
  over: boolean;
  editable: boolean;
  /** What the site may do with it, and the functions that work with it; null with nothing to say. */
  access: string | null;
  functions: string | null;
  onExpand: (id: string) => void;
  onField: (table: TableDef, field: FieldDef) => void;
}, 'table'>;

/** The connector a relationship is drawn from: big enough for a finger where there is no mouse. */
const HANDLE = '!size-3 !border-2 !border-card !bg-primary transition-transform hover:scale-150 pointer-coarse:!size-5';

export const TableNode = memo(function TableNode({ data, selected, positionAbsoluteX: x, positionAbsoluteY: y, width = 0, height = 0 }: NodeProps<TableNodeType>) {
  const { t } = usePluginT();
  const { table, fields, state, issues, expanded, editable } = data;
  // While a relationship is drawn, the table under the pointer is where it would go.
  const target = useConnection((c) => c.inProgress && c.to !== null && c.to.x >= x && c.to.x <= x + width && c.to.y >= y && c.to.y <= y + height);
  const long = fields.length > SHOWN_FIELDS;
  const shown = long && !expanded ? fields.slice(0, SHOWN_FIELDS) : fields;
  const errors = issues.some((i) => i.severity === 'error');
  const far = useFar();
  return (
    <>
      <div
        className={cn(
          'flex h-full flex-col overflow-hidden rounded-lg border bg-card text-card-foreground shadow-sm',
          selected && 'border-primary ring-1 ring-primary',
          (target || data.over) && 'border-primary bg-primary/10 ring-2 ring-primary',
          !table.enabled && 'border-dashed',
        )}
      >
        {far ? (
          // The marks are too small to see from here: a problem, or a change to publish, tints the table instead.
          <div className={cn('flex h-full items-center justify-center p-2 text-center font-semibold leading-[1.1] [overflow-wrap:anywhere]',
            errors ? 'bg-destructive/20' : state ? 'bg-primary/20' : 'bg-muted')}
            title={[state && t(`diagram.state.${state}`), ...issues.map((i) => i.message)].filter(Boolean).join('\n') || undefined}
            style={{ fontSize: nameSize(table.displayName, height) }}>
            {table.displayName}
          </div>
        ) : <>
        <div className="flex shrink-0 items-center gap-2 border-b bg-muted px-3" style={{ height: HEAD_HEIGHT }}>
          <div className="min-w-0 flex-1 leading-tight">
            <div className="truncate text-sm font-semibold">{table.displayName}</div>
            <div className="truncate font-mono text-2xs text-muted-foreground">{table.apiName}</div>
          </div>
          {issues.length > 0 ? (
            <span role="img" aria-label={t('diagram.issues', { count: issues.length })} title={issues.map((i) => i.message).join('\n')}>
              <AlertTriangle className={cn('size-4', errors ? 'text-destructive-text' : 'text-muted-foreground')} aria-hidden />
            </span>
          ) : null}
          {state ? <Badge tone={state === 'new' ? 'default' : 'secondary'}>{t(`diagram.state.${state}`)}</Badge> : null}
        </div>
        <div className="py-1">
          {shown.length === 0 ? <p className="px-3 text-xs leading-6 text-muted-foreground">{t('model.noFields')}</p> : null}
          {shown.map((field) => (
            // By mouse or touch; the keyboard reaches the same fields in the panel, without 12 stops per table.
            <button
              key={field.id}
              type="button"
              tabIndex={-1}
              disabled={!editable}
              onClick={(e) => {
                e.stopPropagation();
                data.onField(table, field);
              }}
              style={{ height: ROW_HEIGHT }}
              className="flex w-full items-center gap-1.5 px-3 text-left text-xs enabled:hover:bg-muted"
            >
              {field.id === table.primaryFieldId ? <KeyRound className="size-3 shrink-0 text-primary" aria-hidden /> : null}
              <span className={cn('truncate', field.deprecated && 'line-through')}>{field.displayName}</span>
              {field.required ? <span className="text-destructive-text" aria-hidden>*</span> : null}
              <span className="ml-auto shrink-0 pl-2 text-2xs text-muted-foreground">{t(`types.${field.type}`)}</span>
            </button>
          ))}
          {long ? (
            <button type="button" tabIndex={-1} onClick={(e) => { e.stopPropagation(); data.onExpand(table.id); }} style={{ height: ROW_HEIGHT }}
              className="w-full px-3 text-left text-xs font-medium text-primary hover:underline">
              {expanded ? t('diagram.fewer') : t('diagram.more', { count: fields.length - SHOWN_FIELDS })}
            </button>
          ) : null}
          {([[Globe, data.access], [Zap, data.functions]] as const).map(([Icon, note], i) => note === null ? null : (
            <p key={i} title={note} style={{ height: ROW_HEIGHT }} className="flex items-center gap-1.5 border-t bg-muted/50 px-3 text-2xs text-muted-foreground">
              <Icon className="size-3 shrink-0" aria-hidden /> <span className="truncate">{note}</span>
            </p>
          ))}
        </div>
        </>}
      </div>
      {([Position.Left, Position.Right] as const).map((side) => (
        <Handle key={side} id={side} type="source" position={side} isConnectable={editable} title={editable ? t('diagram.connect') : undefined}
          className={cn(HANDLE, !editable && 'invisible')} style={{ top: HEAD_HEIGHT / 2 }} />
      ))}
    </>
  );
});
