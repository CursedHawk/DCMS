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
- **A collection's order is a switch per collection:** newest first (the default, and exactly what
  it was) or by hand. By hand, `content_items."Position"` orders every list of it, the public API's
  included, as soon as a row is dropped; items without a place come after, newest first. There is no
  settings table: a collection is ordered by hand while any of its items has a place. Moves name a
  neighbour, not a number, because the console holds only the pages it has loaded. Between
  environments the order is a kind of its own, `content-order`, that goes where its content goes and is
  locked when its content is.
- **Moving a stage moves the route.** A stage takes deployments from the one before it, so a new order
  that kept the old routes would draw one pipeline and run another. The new order and the routes are
  one save, shown and confirmed first. The order is the whole pipeline: a route set by hand to another
  stage gives way (decided 2026-12-27, it left the board and the deployments disagreeing), each
  solution's own pipeline follows, and so does what deploys by itself. Temporary environments still
  merge back. Production is always last, and stages do not change lanes: each lane is a repository.
- **The menu is each member's own**, per workspace (`tenancy.menu_layouts`): the order within each
  section and what is left out. It arranges what the server already allows, so it grants and
  refuses nothing; an entry it does not name, a new app, comes last in its section.
- **A site's menus are ordered where they are written.** In the React builder that is `navigation` in
  `dcms/app.json`. In the HTML builder it is the links inside each `data-dcms-nav="menu"` of a header,
  footer or page, moved in the file itself: `site.json.nav` is rendered only on sites with
  `renderNav`, which new ones switch off, so ordering that alone would change nothing visitors see.
- **A board stores no card order** (decided 2026-12-27). A Dynamic Apps view may name a choice field
  (`boardFieldId`; `board` in a saved view), and its options are the columns. A drop is the ordinary
  update of that field, with the record's version; the view's sort says where the card then stands.
  A position per record would cost a column and a second write per drag, and mean nothing under a
  filter. On a tenant's site the board drags natively, beside a select on every card: visitors should
  not download dnd-kit for it.
- **Left alone:** the GrapesJS canvases, whose sorter is part of the editor, and the IDE's file tree.

## Consequences

- About 42 KB (gzip) more in the first load of both consoles.
- While dragging, dnd-kit moves the elements itself. A test has to let a dropped item come to rest
  before it picks up the next (`e2e/fixtures/dnd.ts` does).
- Escape during a drag is caught on `window`, or the dialog around the list would close instead.
