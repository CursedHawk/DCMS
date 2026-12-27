import { useDragDropManager, useDragOperation } from '@dnd-kit/react';
import { useEffect } from 'react';

/**
 * Escape during a drag cancels the drag, and only that. A dialog or popover around the list hears
 * the key on `document`, before dnd-kit does, and would close with the drag still going; `window`
 * comes before both.
 */
export function EscapeCancels() {
  const manager = useDragDropManager();
  const dragging = useDragOperation().source !== null;
  useEffect(() => {
    if (!dragging) return;
    const cancel = (event: KeyboardEvent) => {
      if (event.key !== 'Escape') return;
      event.preventDefault();
      event.stopPropagation();
      void manager?.actions.stop({ event, canceled: true });
    };
    window.addEventListener('keydown', cancel, true);
    return () => window.removeEventListener('keydown', cancel, true);
  }, [dragging, manager]);
  return null;
}
