import { memo } from 'react';
import { cn } from '@dcms/ui';
import { BaseEdge, EdgeLabelRenderer, getSmoothStepPath, Position, type Edge, type EdgeProps } from '@xyflow/react';
import { useFar } from './far';
import type { End, Line } from './graph';

export type RelationshipEdgeType = Edge<{
  line: Line;
  label: string;
  /** One of its tables is selected: among many lines, these are the ones looked for. */
  near: boolean;
  /** A row rule of the selected table goes this way. */
  rule: boolean;
  onPick: () => void;
}, 'relationship'>;

const position = (end: End) => (end.side === 'left' ? Position.Left : Position.Right);

/** The end's mark, against its table: a crow's foot for many records, a bar for one. */
function mark({ x, y, side, many }: End): string {
  const out = side === 'left' ? -1 : 1;
  return many
    ? `M ${x} ${y - 6} L ${x + 11 * out} ${y} L ${x} ${y + 6}`
    : `M ${x + 8 * out} ${y - 6} L ${x + 8 * out} ${y + 6}`;
}

export const RelationshipEdge = memo(function RelationshipEdge({ id, data, selected }: EdgeProps<RelationshipEdgeType>) {
  const far = useFar();
  if (!data) return null;
  const { source, target } = data.line;
  const [path, x, y] = getSmoothStepPath({
    sourceX: source.x, sourceY: source.y, sourcePosition: position(source),
    targetX: target.x, targetY: target.y, targetPosition: position(target),
    borderRadius: 8,
    offset: 28,
  });
  const strong = selected || data.near || data.rule;
  const stroke = strong ? 'hsl(var(--primary))' : 'hsl(var(--muted-foreground))';
  return (
    <>
      <BaseEdge id={id} path={path} interactionWidth={20} style={{ stroke, strokeWidth: selected ? 2.5 : strong ? 1.75 : 1.25, strokeDasharray: data.rule ? '7 4' : undefined }} />
      <path d={`${mark(source)} ${mark(target)}`} fill="none" stroke={stroke} strokeWidth={1.5} />
      {far ? null : <EdgeLabelRenderer>
        <span
          // For the mouse: the line itself takes the keyboard and has the name.
          aria-hidden
          onClick={data.onPick}
          className={cn(
            'nopan pointer-events-auto absolute cursor-pointer rounded border bg-background px-1 text-2xs',
            strong ? 'z-10 border-primary text-foreground' : 'text-muted-foreground',
          )}
          style={{ transform: `translate(-50%, -50%) translate(${x}px, ${y}px)` }}
        >
          {data.label}
        </span>
      </EdgeLabelRenderer>}
    </>
  );
});
