import type { ReactNode } from 'react';
import { Binary, Braces, Calendar, CalendarClock, GripVertical, Hash, Image, Link2, List, ListChecks, Mail, Table2, Text, ToggleLeft, Type, type LucideIcon } from 'lucide-react';
import { cn, useDragSource } from '@dcms/ui';
import { usePluginT } from '@dcms/plugin-ui';
import { FIELD_TYPES, type ChoiceSetDef, type FieldType } from '../../api';

/** What the palette hands out: a table for the canvas, or a field for one of its tables. */
export type Piece = { piece: 'table' } | { piece: 'field'; type: FieldType; choiceSet?: ChoiceSetDef };

const ICONS: Record<FieldType, LucideIcon> = {
  text: Type, longText: Text, integer: Hash, decimal: Binary, boolean: ToggleLeft, date: Calendar, dateTime: CalendarClock,
  email: Mail, url: Link2, choice: List, multiChoice: ListChecks, media: Image, json: Braces,
};

/** What a diagram is built from: dragged onto it, or clicked, which does the same without dragging. */
export function Palette({ choiceSets, onAdd }: { choiceSets: ChoiceSetDef[]; onAdd: (piece: Piece) => void }) {
  const { t } = usePluginT();
  return (
    <div role="group" aria-label={t('diagram.palette')} className="flex gap-3 overflow-auto border-b p-2 lg:flex-col lg:border-b-0 lg:border-r">
      <Group>
        <Item id="table" piece={{ piece: 'table' }} icon={Table2} label={t('diagram.table')} onAdd={onAdd} />
      </Group>
      <Group title={t('diagram.fields')}>
        {FIELD_TYPES.map((type) => (
          <Item key={type} id={type} piece={{ piece: 'field', type }} icon={ICONS[type]} label={t(`types.${type}`)} onAdd={onAdd} />
        ))}
      </Group>
      {choiceSets.length > 0 ? (
        <Group title={t('model.choiceSets')}>
          {choiceSets.map((set) => (
            <Item key={set.id} id={set.id} piece={{ piece: 'field', type: 'choice', choiceSet: set }} icon={List} label={set.displayName} onAdd={onAdd} />
          ))}
        </Group>
      ) : null}
    </div>
  );
}

function Group({ title, children }: { title?: string; children: ReactNode }) {
  return (
    <div className="flex shrink-0 items-center gap-1 lg:block lg:space-y-1">
      {title ? <h4 className="px-1 text-2xs font-semibold uppercase text-muted-foreground">{title}</h4> : null}
      {children}
    </div>
  );
}

function Item({ id, piece, icon: Icon, label, onAdd }: { id: string; piece: Piece; icon: LucideIcon; label: string; onAdd: (piece: Piece) => void }) {
  const { ref, dragging } = useDragSource<Piece>({ id: `piece:${id}`, data: piece });
  return (
    <button
      ref={ref}
      type="button"
      onClick={() => onAdd(piece)}
      className={cn(
        'flex shrink-0 cursor-grab select-none items-center gap-1.5 rounded-md border bg-card px-2 py-1 text-left text-xs hover:border-primary',
        'whitespace-nowrap lg:w-full lg:whitespace-normal',
        dragging && 'opacity-50',
      )}
    >
      <Icon className="size-3.5 shrink-0 text-muted-foreground" aria-hidden />
      <span className="min-w-0 flex-1">{label}</span>
      <GripVertical className="hidden size-3 shrink-0 text-muted-foreground lg:block" aria-hidden />
    </button>
  );
}
