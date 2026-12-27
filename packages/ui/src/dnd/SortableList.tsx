import { Accessibility, AutoScroller, type defaultPreset } from '@dnd-kit/dom';
import { DragDropProvider } from '@dnd-kit/react';
import { isSortable, useSortable } from '@dnd-kit/react/sortable';
import { GripVertical } from 'lucide-react';
import { Fragment, useMemo, useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { cn } from '../cn';
import { edgeScroll } from './edgeScroll';
import { EscapeCancels } from './EscapeCancels';

/**
 * Moved from one place to another. Return `false` when the new order is not taken (yet) -- a
 * confirmation is asked first, say -- and the list goes back to the order it is given.
 */
export type OnMove = (from: number, to: number) => void | false;

type Plugins = (typeof defaultPreset)['plugins'];
type AccessibilityOptions = NonNullable<ConstructorParameters<typeof Accessibility>[1]>;

/** The item an announcement is about. */
const labelOf = (source: { data: Record<string, unknown> } | null) => String(source?.data.label ?? '');

/**
 * The drag behaviour of one ordered list (ADR 0049), for a list with markup of its own (a table's
 * rows): items call `useSortableItem`. Anything else is a `SortableList`.
 */
export function SortableArea({ onMove, children }: { onMove: OnMove; children: ReactNode }) {
  const { t } = useTranslation('common');
  /*
   * While dragging, dnd-kit moves the elements itself. An order that was not taken leaves them
   * where they were dropped, and React, whose order never changed, has nothing to correct: a new
   * key draws the list again.
   */
  const [drawn, setDrawn] = useState(0);
  const plugins = useMemo(() => {
    // An item is over its own place as soon as it is picked up; only a new place is news.
    let announced = -1;
    const options: AccessibilityOptions = {
      screenReaderInstructions: { draggable: t('dnd.instructions') },
      announcements: {
        dragstart: ({ operation: { source } }) => {
          announced = isSortable(source) ? source.index : -1;
          return t('dnd.picked', { name: labelOf(source) });
        },
        dragover: ({ operation: { source } }) => {
          if (!isSortable(source) || source.index === announced) return undefined;
          announced = source.index;
          return t('dnd.moved', { name: labelOf(source), position: source.index + 1 });
        },
        dragend: ({ operation: { source }, canceled }) =>
          canceled || !isSortable(source)
            ? t('dnd.cancelled', { name: labelOf(source) })
            : t('dnd.dropped', { name: labelOf(source), position: source.index + 1 }),
      },
    };
    return (defaults: Plugins) => [
      ...defaults.filter((p) => p !== Accessibility && p !== AutoScroller),
      edgeScroll,
      Accessibility.configure(options),
    ];
  }, [t]);
  return (
    <DragDropProvider
      plugins={plugins}
      onDragEnd={({ canceled, operation: { source } }) => {
        if (canceled || !isSortable(source) || source.initialIndex === source.index) return;
        if (onMove(source.initialIndex, source.index) === false) setDrawn((n) => n + 1);
      }}
    >
      <EscapeCancels />
      <Fragment key={drawn}>{children}</Fragment>
    </DragDropProvider>
  );
}

/** One item of a `SortableArea`: `ref` goes on its element, `handle` somewhere inside it. */
export function useSortableItem({
  id,
  index,
  label,
  disabled = false,
}: {
  id: string;
  index: number;
  /** Names it for a screen reader. */
  label: string;
  disabled?: boolean;
}) {
  const { t } = useTranslation('common');
  const { ref, handleRef, isDragging } = useSortable({ id, index, data: { label }, disabled });
  // There even when it cannot be used: without one dnd-kit makes the whole item the handle, and a
  // disabled button of everything in it.
  const handle = (
    <button
      type="button"
      ref={handleRef}
      disabled={disabled}
      aria-label={t('dnd.handle', { name: label })}
      aria-roledescription={t('dnd.role')}
      className={cn(
        'inline-flex h-6 w-5 shrink-0 cursor-grab touch-none items-center justify-center rounded text-muted-foreground',
        'hover:text-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring',
        isDragging && 'cursor-grabbing text-foreground',
        disabled && 'invisible',
      )}
    >
      <GripVertical className="h-4 w-4" aria-hidden />
    </button>
  );
  return { ref, handle, dragging: isDragging };
}

/**
 * An ordered list people arrange, by its handles or by keyboard (Space, arrows, Space).
 *
 * <p>Keep a way that needs no dragging beside it -- arrow buttons, a menu: WCAG 2.2 asks for one
 * (2.5.7), and it is the quick one for a single step.</p>
 */
export function SortableList<T>({
  items,
  getId,
  getLabel,
  onMove,
  children,
  as: List = 'ul',
  disabled,
  className,
  itemClassName,
  'aria-label': ariaLabel,
}: {
  items: readonly T[];
  getId: (item: T, index: number) => string;
  getLabel: (item: T, index: number) => string;
  onMove: OnMove;
  /** An item's content; `handle` keeps its place, unseen, while the list or the item is disabled. */
  children: (item: T, handle: ReactNode, index: number) => ReactNode;
  as?: 'ul' | 'ol';
  /** The whole list, or some items: those neither move nor make way. */
  disabled?: boolean | ((item: T) => boolean);
  className?: string;
  itemClassName?: string | ((item: T, index: number) => string | undefined);
  'aria-label'?: string;
}) {
  return (
    <SortableArea onMove={onMove}>
      <List aria-label={ariaLabel} className={className}>
        {items.map((item, index) => (
          <SortableRow
            key={getId(item, index)}
            id={getId(item, index)}
            index={index}
            label={getLabel(item, index)}
            disabled={typeof disabled === 'function' ? disabled(item) : disabled}
            className={typeof itemClassName === 'function' ? itemClassName(item, index) : itemClassName}
          >
            {(handle) => children(item, handle, index)}
          </SortableRow>
        ))}
      </List>
    </SortableArea>
  );
}

function SortableRow({
  id,
  index,
  label,
  disabled,
  className,
  children,
}: {
  id: string;
  index: number;
  label: string;
  disabled?: boolean;
  className?: string;
  children: (handle: ReactNode) => ReactNode;
}) {
  const { ref, handle, dragging } = useSortableItem({ id, index, label, disabled });
  return (
    <li ref={ref} className={cn(className, dragging && 'relative z-10 bg-background shadow-lg')}>
      {children(handle)}
    </li>
  );
}
