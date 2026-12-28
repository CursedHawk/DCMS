import '@xyflow/react/style.css';
import { useCallback, useEffect, useMemo, useRef, useState, type CSSProperties, type ReactNode } from 'react';
import { Globe, LayoutGrid, Maximize, Maximize2, Minimize2, Zap } from 'lucide-react';
import { Button, cn, DragArea, toast, useDropTarget, useTheme } from '@dcms/ui';
import { usePluginT } from '@dcms/plugin-ui';
import {
  Background,
  ConnectionMode,
  Controls,
  MiniMap,
  Position,
  ReactFlow,
  ReactFlowProvider,
  useNodesState,
  useReactFlow,
  useViewportStore,
  type AriaLabelConfig,
  type OnConnectEnd,
  type Viewport,
} from '@xyflow/react';
import type { AppConfig, FieldDef, Positions, TableDef } from '../../api';
import { functionsOf, useAppFunctions, type TableFunction } from '../../appFunctions';
import { isPublic, rulePaths } from '../access';
import { UndoButtons } from '../ModelTab';
import type { ModelEditor } from '../useModelEditor';
import { issuesOf, lines, stateOf, tableAt } from './graph';
import { arrange, free, HEAD_HEIGHT, heightOf, NODE_WIDTH, place, type Box } from './layout';
import { Palette, type Piece } from './Palette';
import { Panel } from './Panel';
import { RelationshipEdge, type RelationshipEdgeType } from './RelationshipEdge';
import { TableNode, type TableNodeType } from './TableNode';

/** The console's colours for what the library draws itself. */
const colours = {
  '--xy-background-color': 'hsl(var(--background))',
  '--xy-background-pattern-color': 'hsl(var(--border))',
  '--xy-attribution-background-color': 'transparent',
  '--xy-controls-button-background-color': 'hsl(var(--card))',
  '--xy-controls-button-background-color-hover': 'hsl(var(--muted))',
  '--xy-controls-button-border-color': 'hsl(var(--border))',
  '--xy-minimap-background-color': 'hsl(var(--card))',
  '--xy-minimap-mask-background-color': 'hsl(var(--muted) / 0.7)',
  '--xy-minimap-node-background-color': 'hsl(var(--muted-foreground) / 0.5)',
} as CSSProperties;

const nodeTypes = { table: TableNode };
const edgeTypes = { relationship: RelationshipEdge };
const fit = { padding: '32px', maxZoom: 1 } as const;

/** Said in advance, so a line can be drawn to a table that is out of view and not in the page. */
const handles = [Position.Left, Position.Right].map((side) => (
  { id: side, type: 'source' as const, position: side, x: side === Position.Left ? -6 : NODE_WIDTH - 6, y: HEAD_HEIGHT / 2 - 6, width: 12, height: 12 }));

type Selection = { kind: 'table' | 'relationship'; id: string } | null;

interface Props {
  slug: string;
  appName: string;
  config: AppConfig;
  editor: ModelEditor;
  selected: string | null;
  onSelect: (id: string | null) => void;
  /** Goes first in the toolbar: the way to the list. */
  leading: ReactNode;
}

/**
 * An app's tables and the relationships between them, to look at and to edit (ADR 0050). Where
 * the tables stand is the team's, kept beside the configuration and never part of it.
 */
export default function Diagram(props: Props) {
  // The first arrangement waits for what is saved: placing twice would throw the tables about.
  return props.editor.positions === undefined ? null : <ReactFlowProvider><Canvas {...props} positions={props.editor.positions} /></ReactFlowProvider>;
}

function Canvas({ slug, appName, config, editor, selected, onSelect, leading, positions }: Props & { positions: Positions }) {
  const { t } = usePluginT();
  const { resolved: theme } = useTheme();
  const flow = useReactFlow<TableNodeType, RelationshipEdgeType>();
  const { editable, live } = editor;
  const canvas = useRef<HTMLDivElement | null>(null);
  const [full, setFull] = useState(false);
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set());
  const [over, setOver] = useState<string | null>(null);
  const [selection, setSelection] = useState<Selection>(selected ? { kind: 'table', id: selected } : null);

  // ---------------------------------------------------------------- the view

  const fitted = useRef<Viewport | null>(null);
  const fitAll = useCallback(async (duration = 0) => {
    await flow.fitView({ ...fit, duration });
    fitted.current = flow.getViewport();
  }, [flow]);
  const room = useViewportStore((s) => `${s.width}x${s.height}`);
  // More or less room, as in full screen: still everything in view, unless somebody has gone to look at a part.
  useEffect(() => {
    const [was, now] = [fitted.current, flow.getViewport()];
    if (was && was.x === now.x && was.y === now.y && was.zoom === now.zoom) void fitAll();
  }, [room, flow, fitAll]);

  // ---------------------------------------------------------------- access and functions

  const [layers, setLayers] = useState({ access: true, functions: true });
  const { apps } = useAppFunctions(slug);
  // Somebody who may not see functions is not told there are none.
  const readable = apps.some((a) => !a.unreadable);
  const functions = useMemo(
    () => new Map<string, TableFunction[]>(readable ? config.tables.map((table) => [table.id, functionsOf(table, slug, config, apps)]) : []),
    [config, slug, apps, readable]);
  const notes = useMemo(() => new Map(config.tables.map((table) => {
    const { read, create, updateOwn, deleteOwn, rules } = table.public;
    const can = [
      read !== 'none' ? `${t('access.readLabel')}: ${t(`access.read.${read}`)}` : null,
      create ? t('access.create') : null, updateOwn ? t('access.updateOwn') : null, deleteOwn ? t('access.deleteOwn') : null,
      rules?.length ? t('access.rules.badge') : null,
    ].filter(Boolean).join(', ');
    const mine = functions.get(table.id) ?? [];
    const named = (reacts: boolean) => mine.filter((f) => f.reacts === reacts).map((f) => f.name).join(', ');
    const [runs, users] = [named(true), named(false)];
    return [table.id, {
      access: layers.access && isPublic(table) ? can : null,
      functions: layers.functions && mine.length > 0
        ? [runs && t('diagram.layers.reactsShort', { names: runs }), users && t('diagram.layers.usesShort', { names: users })].filter(Boolean).join(' · ')
        : null,
    }];
  })), [config, functions, layers, t]);

  const height = useCallback((table: TableDef) => {
    const { access = null, functions: runs = null } = notes.get(table.id) ?? {};
    return heightOf(table, expanded.has(table.id), Number(access !== null) + Number(runs !== null));
  }, [expanded, notes]);
  /** With room for both notes, so that showing them does not push a table into the next. */
  const roomy = useCallback((table: TableDef) => heightOf(table, expanded.has(table.id), 2), [expanded]);
  // What stands somewhere stays there while the model changes, saved or not.
  const shown = useRef<Positions>({});
  const placed = useMemo(() => place(config, { ...shown.current, ...positions }, roomy), [config, positions, roomy]);
  useEffect(() => { shown.current = placed; }, [placed]);

  // ---------------------------------------------------------------- tables

  const pick = useRef<(next: Selection) => void>(() => undefined);
  const onField = useRef<(table: TableDef, field: FieldDef) => void>(() => undefined);
  // Apart from where they stand and what is selected: neither is a reason to draw a hundred tables again.
  const contents = useMemo(() => new Map(config.tables.map((table): [string, TableNodeType['data']] => [table.id, {
    table,
    fields: editor.fieldsOf(table),
    state: stateOf(table, live?.tables ?? null),
    issues: issuesOf(table, editor.issues),
    expanded: expanded.has(table.id),
    over: false,
    editable,
    ...notes.get(table.id)!,
    onExpand: (id) => setExpanded((now) => {
      const next = new Set(now);
      if (!next.delete(id)) next.add(id);
      return next;
    }),
    onField: (...args) => onField.current(...args),
    // eslint-disable-next-line react-hooks/exhaustive-deps -- fieldsOf is as new as the config and a pending move
  }])), [config, live, editor.issues, editor.pending, expanded, editable, notes]);
  const wanted = useMemo<TableNodeType[]>(() => config.tables.map((table) => ({
    id: table.id,
    type: 'table',
    position: placed[table.id]!,
    width: NODE_WIDTH,
    height: height(table),
    // Fixed, so known: fitting the view counts tables that have not been drawn yet.
    measured: { width: NODE_WIDTH, height: height(table) },
    handles,
    selected: selection?.id === table.id,
    // Over the ones it is dragged across; lines stay under every table, so none runs through its text.
    zIndex: selection?.id === table.id ? 1 : 0,
    ariaLabel: t('diagram.tableLabel', { name: table.displayName, count: table.fields.length }),
    data: over === table.id ? { ...contents.get(table.id)!, over: true } : contents.get(table.id)!,
  })), [config, contents, placed, height, selection, over, t]);

  const [nodes, setNodes, onNodesChange] = useNodesState<TableNodeType>(wanted);
  const dragging = useRef(false);
  useEffect(() => {
    // Somebody else's move waits until this one ends: a table does not leave the hand that holds it.
    setNodes((now) => (dragging.current ? wanted.map((n) => ({ ...n, position: now.find((x) => x.id === n.id)?.position ?? n.position })) : wanted));
  }, [wanted, setNodes]);

  const boxes = useMemo(() => new Map<string, Box>(nodes.map((n) => [n.id, { ...n.position, width: NODE_WIDTH, height: n.height ?? 0 }])), [nodes]);

  /** Saves where these tables stand, with every table never placed before: from here on all of them stay put. */
  const settle = (moved: Positions, undoable = true) => {
    const before = { ...placed };
    editor.moveTables({ ...Object.fromEntries(Object.entries(placed).filter(([id]) => !positions[id])), ...moved });
    if (undoable) editor.remember({ kind: 'layout', positions: Object.fromEntries(Object.keys(moved).filter((id) => before[id]).map((id) => [id, before[id]!])) });
  };
  // Arrow keys move a little at a time: saved, and undone, as the one move they make up.
  const pendingMove = useRef<{ timer: number; moved: Positions } | null>(null);
  const settleLater = (moved: Positions) => {
    window.clearTimeout(pendingMove.current?.timer);
    const all = { ...pendingMove.current?.moved, ...moved };
    pendingMove.current = {
      moved: all,
      timer: window.setTimeout(() => {
        pendingMove.current = null;
        settle(all);
      }, 400),
    };
  };

  // ---------------------------------------------------------------- relationships

  const edges = useMemo<RelationshipEdgeType[]>(() => {
    const at = lines(config.relationships, boxes);
    const chosen = layers.access ? config.tables.find((x) => x.id === selection?.id) : undefined;
    const rules = chosen ? rulePaths(config, chosen) : null;
    const name = (id: string) => config.tables.find((x) => x.id === id)?.displayName ?? id;
    return config.relationships.filter((r) => at.has(r.id)).map((r) => {
      const line = at.get(r.id)!;
      const label = r.displayName ?? r.apiName;
      return {
        id: r.id, type: 'relationship', source: r.sourceTableId, target: r.targetTableId,
        sourceHandle: line.source.side, targetHandle: line.target.side,
        selected: selection?.id === r.id,
        ariaLabel: t('diagram.relationshipLabel', { name: label, source: name(r.sourceTableId), target: name(r.targetTableId) }),
        data: { line, label, rule: rules?.has(r.id) ?? false, onPick: () => pick.current({ kind: 'relationship', id: r.id }), near: selection?.id === r.sourceTableId || selection?.id === r.targetTableId },
      };
    });
  }, [config, boxes, selection, layers.access, t]);

  // Drawn from a connector to anywhere on a table, its own included.
  const onConnectEnd: OnConnectEnd = (_, { from, to, fromNode }) => {
    if (!to || !fromNode || !from || Math.hypot(to.x - from.x, to.y - from.y) < 24) return;
    const target = tableAt(to, boxes);
    if (!target) return;
    // Letting go over the table it came from is a click on it as well, which selects it: after that.
    window.setTimeout(() => void open(() => editor.edit({ kind: 'relationship', initial: { source: fromNode.id, target } })));
  };

  // ---------------------------------------------------------------- selection and forms

  /** Something else is about to be shown: only when the open form may go. */
  const open = async (next: () => void) => {
    if (await editor.leave()) next();
  };
  const select = (next: Selection) => {
    setSelection(next);
    onSelect(next?.kind === 'table' ? next.id : null);
    const relationship = next?.kind === 'relationship' ? config.relationships.find((r) => r.id === next.id) : undefined;
    editor.edit(relationship && editable ? { kind: 'relationship', relationship } : null);
  };
  /**
   * The diagram says table by table and line by line what is selected now. One click can be several
   * of those: they become one question, and one answer. Refused, the selection goes back.
   */
  const picked = useRef<{ next: Selection } | null>(null);
  pick.current = (next) => {
    const waiting = picked.current !== null;
    if (!waiting || next) picked.current = { next };
    if (waiting) return;
    queueMicrotask(() => {
      const { next: last } = picked.current!;
      picked.current = null;
      if (last?.id === selection?.id) return;
      void editor.leave().then((may) => {
        if (may) select(last);
        else setNodes((now) => now.map((n) => ({ ...n, selected: n.id === selection?.id })));
      });
    });
  };
  onField.current = (table, field) => void open(() => {
    setSelection({ kind: 'table', id: table.id });
    onSelect(table.id);
    editor.edit({ kind: 'field', table, field });
  });

  // A table just made is the one to go on with.
  const { made } = editor;
  const seen = useRef(made);
  useEffect(() => {
    if (!made || made === seen.current) return;
    seen.current = made;
    setSelection({ kind: 'table', id: made });
    onSelect(made);
  }, [made, onSelect]);

  const table = config.tables.find((x) => x.id === (selection?.kind === 'table' ? selection.id : null)) ?? null;
  const relationship = config.relationships.find((x) => x.id === (selection?.kind === 'relationship' ? selection.id : null)) ?? null;

  // ---------------------------------------------------------------- adding

  const newTable = (point: { x: number; y: number }) => {
    const id = crypto.randomUUID();
    const spot = free({ x: Math.round(point.x), y: Math.round(point.y), width: NODE_WIDTH, height: HEAD_HEIGHT * 2 }, boxes.values());
    const unsaved = Object.fromEntries(Object.entries(placed).filter(([other]) => !positions[other]));
    editor.edit({ kind: 'table', placed: { id, positions: { ...unsaved, [id]: { x: spot.x, y: spot.y } } } });
  };
  const newField = (to: TableDef, piece: Extract<Piece, { piece: 'field' }>) => {
    setSelection({ kind: 'table', id: to.id });
    onSelect(to.id);
    editor.edit({ kind: 'field', table: to, initial: { type: piece.type, choiceSet: piece.choiceSet } });
  };
  const drop = (piece: Piece, point: { x: number; y: number }) => {
    const at = flow.screenToFlowPosition(point);
    if (piece.piece === 'table') return void open(() => newTable({ x: at.x - NODE_WIDTH / 2, y: at.y - HEAD_HEIGHT / 2 }));
    const to = config.tables.find((x) => x.id === tableAt(at, boxes));
    if (to) void open(() => newField(to, piece));
    else toast.info(t('diagram.dropOnTable'));
  };
  const add = (piece: Piece) => {
    if (piece.piece === 'field') {
      if (table) void open(() => newField(table, piece));
      else toast.info(t('diagram.selectTable'));
      return;
    }
    const area = canvas.current!.getBoundingClientRect();
    const middle = flow.screenToFlowPosition({ x: area.x + area.width / 2, y: area.y + area.height / 2 });
    void open(() => newTable({ x: middle.x - NODE_WIDTH / 2, y: middle.y - HEAD_HEIGHT }));
  };

  const labels = useMemo<Partial<AriaLabelConfig>>(() => ({
    'node.a11yDescription.default': t(editable ? 'diagram.a11y.table' : 'diagram.a11y.select'),
    'node.a11yDescription.keyboardDisabled': t(editable ? 'diagram.a11y.table' : 'diagram.a11y.select'),
    'node.a11yDescription.ariaLiveMessage': ({ x, y }) => t('diagram.a11y.moved', { x, y }),
    'edge.a11yDescription.default': t('diagram.a11y.select'),
    'controls.ariaLabel': t('diagram.a11y.controls'),
    'controls.zoomIn.ariaLabel': t('diagram.zoomIn'),
    'controls.zoomOut.ariaLabel': t('diagram.zoomOut'),
    'minimap.ariaLabel': t('diagram.a11y.map'),
    'handle.ariaLabel': t('diagram.connect'),
  }), [t, editable]);

  const stage = (
    <Stage ref={canvas}>
      <ReactFlow<TableNodeType, RelationshipEdgeType>
        aria-label={t('diagram.label')}
        nodes={nodes}
        edges={edges}
        nodeTypes={nodeTypes}
        edgeTypes={edgeTypes}
        onNodesChange={(changes) => {
          const moves = changes.getByType('position');
          onNodesChange(changes);
          const turned = new Map(changes.getByType('select').map((c) => [c.id, c.selected]));
          if (turned.size > 0) {
            const now = nodes.filter((n) => turned.get(n.id) ?? n.selected);
            // Several at once are for moving together; there is no one of them to show.
            pick.current(now.length === 1 ? { kind: 'table', id: now[0]!.id } : null);
          }
          if (moves.length === 0) return;
          dragging.current = moves.some((m) => m.dragging);
          if (dragging.current) return;
          const moved = Object.fromEntries(moves.flatMap((m) => (m.position ? [[m.id, { x: Math.round(m.position.x), y: Math.round(m.position.y) }]] : [])));
          const real = Object.entries(moved).some(([id, p]) => p.x !== placed[id]?.x || p.y !== placed[id]?.y);
          if (real) settleLater(moved);
        }}
        onEdgesChange={(changes) => {
          const turned = changes.getByType('select');
          const on = turned.find((c) => c.selected);
          if (turned.length > 0) pick.current(on ? { kind: 'relationship', id: on.id } : null);
        }}
        onConnectEnd={onConnectEnd}
        connectionMode={ConnectionMode.Loose}
        connectOnClick={false}
        connectionDragThreshold={4}
        connectionLineStyle={{ stroke: 'hsl(var(--primary))', strokeWidth: 2 }}
        nodesDraggable={editable}
        nodesConnectable={editable}
        nodeDragThreshold={4}
        edgesReconnectable={false}
        deleteKeyCode={null}
        zIndexMode="manual"
        onlyRenderVisibleElements={config.tables.length > 40}
        // Not its own `fitView`: that waits for a table to be drawn, and with only those in view drawn
        // a large model whose first corner is empty never got one.
        onInit={() => void fitAll()}
        minZoom={0.1}
        maxZoom={1.75}
        forceColorMode={theme}
        style={colours}
        ariaLabelConfig={labels}
      >
        <Background />
        <Controls showInteractive={false} fitViewOptions={fit} onFitView={() => void fitAll()} aria-label={t('diagram.a11y.controls')} />
        {config.tables.length > 5 ? <MiniMap pannable zoomable className="hidden md:block" style={{ width: 130, height: 90 }} /> : null}
      </ReactFlow>
    </Stage>
  );

  return (
    <div className={cn('flex flex-col rounded-lg border bg-card', full ? 'fixed inset-0 z-40 rounded-none border-0' : 'h-[max(32rem,calc(100dvh-16rem))]')}>
      <div role="toolbar" aria-label={t('diagram.tools')} className="flex flex-wrap items-center gap-2 border-b p-2">
        {leading}
        {editable ? <UndoButtons editor={editor} /> : null}
        <div role="group" aria-label={t('diagram.layers.show')} className="flex gap-1">
          {([['access', Globe], ...(readable ? [['functions', Zap] as const] : [])] as const).map(([layer, Icon]) => (
            <Button key={layer} variant={layers[layer] ? 'secondary' : 'ghost'} size="sm" aria-pressed={layers[layer]}
              onClick={() => setLayers((now) => ({ ...now, [layer]: !now[layer] }))}>
              <Icon className="size-4" aria-hidden /> {t(`diagram.layers.${layer}`)}
            </Button>
          ))}
        </div>
        <div className="ml-auto flex flex-wrap gap-1">
          {editable ? (
            <Button variant="ghost" size="sm" onClick={() => {
              settle(arrange(config, roomy));
              // Once they stand there.
              window.setTimeout(() => void fitAll(200), 50);
            }}>
              <LayoutGrid className="size-4" aria-hidden /> {t('diagram.arrange')}
            </Button>
          ) : null}
          <Button variant="ghost" size="sm" onClick={() => void fitAll(200)}>
            <Maximize className="size-4" aria-hidden /> {t('diagram.fit')}
          </Button>
          <Button variant="ghost" size="sm" aria-pressed={full} onClick={() => setFull((now) => !now)}>
            {full ? <Minimize2 className="size-4" aria-hidden /> : <Maximize2 className="size-4" aria-hidden />} {t(full ? 'diagram.window' : 'diagram.full')}
          </Button>
        </div>
      </div>
      {/* Around the grid: what follows the pointer is an element too, and would take a cell in it. */}
      <DragArea<Piece, { canvas: true }>
        onDrop={(piece, _, point) => drop(piece, point)}
        onMove={(piece, point) => setOver(point && piece.piece === 'field' ? tableAt(flow.screenToFlowPosition(point), boxes) : null)}
        overlay={(piece) => (
          <span className="inline-block rounded-md border border-primary bg-card px-2 py-1 text-xs shadow-lg">
            {piece.piece === 'table' ? t('diagram.table') : piece.choiceSet?.displayName ?? t(`types.${piece.type}`)}
          </span>
        )}
      >
        <div className={cn(
          'grid min-h-0 flex-1 grid-cols-1 lg:grid-rows-[minmax(0,1fr)]',
          editable ? 'grid-rows-[auto_minmax(0,1fr)_minmax(0,45%)] lg:grid-cols-[10rem_minmax(0,1fr)_20rem]' : 'grid-rows-[minmax(0,1fr)_minmax(0,40%)] lg:grid-cols-[minmax(0,1fr)_20rem]',
        )}>
          {editable ? <Palette choiceSets={config.choiceSets} onAdd={add} /> : null}
          {stage}
          <Panel slug={slug} appName={appName} apps={readable ? apps : []} functions={functions} editor={editor} table={table} relationship={relationship} onSelectRelationship={(id) => void open(() => select({ kind: 'relationship', id }))} />
        </div>
      </DragArea>
    </div>
  );
}

/** The one place pieces are dropped; which table is under them is the diagram's to tell. */
function Stage({ ref, children }: { ref: React.RefObject<HTMLDivElement | null>; children: ReactNode }) {
  const { ref: target } = useDropTarget<Piece, { canvas: true }>({ id: 'canvas', data: { canvas: true } });
  return (
    <div className="min-h-0 min-w-0" ref={(element) => { ref.current = element; target(element); }}>
      {children}
    </div>
  );
}
