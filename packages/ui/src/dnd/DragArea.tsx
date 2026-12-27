import { pointerIntersection } from '@dnd-kit/collision';
import { Accessibility, AutoScroller, type defaultPreset, PointerSensor } from '@dnd-kit/dom';
import { DragDropProvider, DragOverlay, useDraggable, useDroppable } from '@dnd-kit/react';
import type { ReactNode } from 'react';
import { edgeScroll } from './edgeScroll';
import { EscapeCancels } from './EscapeCancels';

type Payload = Record<string, unknown>;

/*
 * The whole card drags, its thumbnail button included; the default refuses a press on any button.
 * A press that does not travel is still a click.
 */
const pointerOnly = [PointerSensor.configure({ preventActivation: (event) => isField(event.target) })];

// Accessibility would make every card a button around its buttons, and tell a reader to press Space.
const plugins = (defaults: (typeof defaultPreset)['plugins']) => [
  ...defaults.filter((p) => p !== Accessibility && p !== AutoScroller),
  edgeScroll,
];

function isField(target: EventTarget | null): boolean {
  return target instanceof Element && target.closest('input, textarea, select, [role="menuitem"]') !== null;
}

/**
 * Things dragged onto other things: files onto folders (ADR 0049).
 *
 * <p>Mouse, pen and touch only. What drags here is a card full of its own buttons, which cannot
 * also be the keyboard's drag handle; every use offers the same move from a menu instead, and
 * reports it in a toast. An ordered list is `SortableList`, which the keyboard can drive.</p>
 */
export function DragArea<S extends Payload, T extends Payload>({
  onDrop,
  onMove,
  overlay,
  children,
}: {
  /** `point`: where the pointer let go, in the window. For a target with places of its own, a canvas. */
  onDrop: (source: S, target: T, point: { x: number; y: number }) => void;
  /** Follows the pointer while something is dragged; null when that ends. */
  onMove?: (source: S, point: { x: number; y: number } | null) => void;
  /** What follows the pointer. */
  overlay: (source: S) => ReactNode;
  children: ReactNode;
}) {
  return (
    <DragDropProvider
      sensors={pointerOnly}
      plugins={plugins}
      onDragMove={({ operation: { source, position } }) => {
        if (source) onMove?.(source.data as S, position.current);
      }}
      onDragEnd={({ canceled, operation: { source, target, position } }) => {
        if (source) onMove?.(source.data as S, null);
        if (!canceled && source && target) onDrop(source.data as S, target.data as T, position.current);
      }}
    >
      <EscapeCancels />
      {children}
      <DragOverlay dropAnimation={null}>{(source) => overlay(source.data as S)}</DragOverlay>
    </DragDropProvider>
  );
}

/** Makes an element draggable within its `DragArea`; `data` is what `onDrop` gets. */
export function useDragSource<S extends Payload>({ id, data, disabled }: { id: string; data: S; disabled?: boolean }) {
  const { ref, isDragging } = useDraggable({ id, data, disabled });
  return { ref, dragging: isDragging };
}

/** Makes an element take drops. Only the one under the pointer does, never the nearest. */
export function useDropTarget<S extends Payload, T extends Payload>({
  id,
  data,
  accepts,
  disabled,
}: {
  id: string;
  data: T;
  /** Refuses a source: a folder into itself. */
  accepts?: (source: S) => boolean;
  disabled?: boolean;
}) {
  const { ref, isDropTarget } = useDroppable({
    id,
    data,
    disabled,
    collisionDetector: pointerIntersection,
    accept: accepts ? (source) => accepts(source.data as S) : undefined,
  });
  return { ref, over: isDropTarget };
}
