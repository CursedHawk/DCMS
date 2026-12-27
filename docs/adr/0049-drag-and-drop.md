# ADR 0049: Drag and drop is one shared module on dnd-kit

**Status:** accepted (2026-12-27), epic #790

## Context

The console dragged in three hand-written ways (native HTML5 in the media library and the IDE's
file tree, arrow buttons everywhere else). Native drag does not work on touch screens, cannot be
driven by a keyboard and says nothing to a screen reader. The user asked for dnd-kit across the
console: folders in the media library, stages and lines, the menu, galleries, and the order of
collections the API serves.

## Decision

- **`@dnd-kit/react` and `@dnd-kit/dom`, pinned to an exact version.** `@dnd-kit/core`, the package
  most articles describe, has had no release since December 2024; this is its successor, which
  supports React 19. It is not 1.0 yet, so **only `packages/ui/src/dnd/` imports it** (an ESLint rule
  says so) and an upgrade touches one folder.
- **Two shapes, exported from `@dcms/ui`** (so plugin screens have them too):
  - `SortableList`: an ordered list with handles. Mouse, touch and keyboard, each step announced in
    the console's language. `onMove` may answer `false`: the list then goes back to its order.
  - `DragArea` with `useDragSource` and `useDropTarget`: things dropped onto other things. Pointer
    and touch only, because what drags is a card full of its own buttons.
- **Dragging is never the only way** (WCAG 2.2, 2.5.7): arrow buttons or a "Move to…" menu stay
  beside it.
- **Files from the desktop stay native.** They arrive as the browser's own drag events, which
  dnd-kit does not handle.
- **Left alone:** the GrapesJS canvases, whose sorter is part of the editor, and the IDE's file tree.

## Consequences

- About 42 KB (gzip) more in the first load of both consoles.
- While dragging, dnd-kit moves the elements itself. A test has to let a dropped item come to rest
  before it picks up the next (`e2e/fixtures/dnd.ts` does).
- Escape during a drag is caught on `window`, or the dialog around the list would close instead.
