# ADR 0050: A Dynamic App's data model is edited on a diagram

**Status:** accepted (2026-12-27), epic #799. Builds on [0021](0021-dynamic-apps.md) (drafts, change
sets) and [0049](0049-drag-and-drop.md) (dragging).

## Context

The Data model tab showed one table at a time, relationships as lines of text, and opened a dialog
for every edit. The user asked for a builder that shows the tables with their relationships and
edits them by dragging. Decided with them: it lives in the tab beside the list, covers the data model, public
access and functions, its arrangement is shared by the team, and edits save at once with undo.

## Decision

- **React Flow (`@xyflow/react`) draws it, dagre arranges it**, both pinned to an exact version and
  imported only by `admin/src/model/diagram/` (an ESLint rule says so). dnd-kit moves things between
  lists; it has no canvas to zoom and no lines. What is dragged *onto* the diagram still uses
  `DragArea`. The "React Flow" credit in the corner stays: its makers ask that only subscribers
  remove it.
- **The list stays**, one click away and remembered in the browser. Phones open on it.
- **Edits are the change sets the list always sent.** The diagram adds no way to change a model: it
  opens the same forms, in a side panel. A relationship that is drawn opens its form filled in, and
  nothing exists until that is saved. Changes made quickly wait for each other, each naming the hash
  the one before it left.
- **Where tables stand is not configuration.** It is a column on the app's row (`apps.apps."Layout"`),
  outside every revision, so moving a table opens no draft, is nothing to publish and does not reach
  git, solutions or other environments. A save names only the tables that moved and the server merges
  it, so two people arranging at once keep each other's work. A table nobody has placed is given free
  space beside one it is related to.
- **Undo is another change set.** The server answers a change with what it did, item by item, before
  and after; the console turns that round. What was deleted returns under its own id, so the values
  records hold for it are found again. It covers a member's own last 50 steps in this visit, and
  refuses when the same item has been changed since: it never takes back somebody else's work.
  `undo.fixture.json` holds both sides to the same examples: the console's test that these are the
  inverses it makes, the server's that they restore the configuration.
- **Open screens hear of each other's changes** through the hint that already exists for plugins
  (`plugin:dynamic-apps:model`). It reaches every console of the tenant, so it names no app and
  carries nothing; a screen that hears it looks at its own app again.
- **The automatic arrangement keeps the shape of a screen.** Where most tables refer to the same few (the HR
  app: 94 tables, 44 of 129 relationships to its employees), columns by relationship alone come out many
  times taller than wide. The tall ones are split side by side.
- **Far out, a table is its name.** Below 40% its fields are grey lines, so the box holds only the name,
  as large as fits and tinted if it has a problem or a change to publish, and lines lose their labels.
  The view stays fitted when its space changes (full screen, a wider window) until somebody zooms or
  moves it.
- **A form saves only over what it was opened on.** Live updates move the draft on under an open form, so
  the draft's hash no longer catches a stale form. Each save compares what it would replace with what the
  form was filled in from, and is refused if a colleague changed it: otherwise it could reopen access they
  had just closed.
- **Access and functions are layers over the same tables.** Access is edited in the panel with the form
  the Public access tab has, and is undone like any other change. Functions are code (ADR 0029), so the
  diagram names them, leads to them and asks the assistant for one, but does not edit them. A member who may
  not read them sees no such layer, rather than a claim that there are none.
- **Dragging is never the only way.** Clicking a piece in the palette adds it, a relationship can be
  added in the panel, and tables move with the arrow keys.

## Consequences

- About 108 KB (gzip) more to download, only when a diagram is opened. The parts of d3 it shares with the
  charts have a chunk of their own in `apps/admin/vite.config.ts`, or opening either would load both.
- Table sizes are fixed rather than measured, so lines and layout are known before anything is
  drawn, and tables out of view need not be. A change to `TableNode`'s height goes in `layout.ts` too.
- Left out: moving a field to another table (that moves data), giving a published relationship other
  tables (the server refuses it), several diagrams for one app, notes and image export.
