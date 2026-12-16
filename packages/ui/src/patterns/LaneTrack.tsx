import type * as React from 'react';
import { cn } from '../cn';

/**
 * Lanes (ADR 0046): the one device that says where in a workspace you are working.
 *
 * <p>A lane is a coloured line, its stages are stations along it in deploy order, the last one is
 * live (a double ring, never red: red stays the destructive colour), and the current environment is
 * the filled station. Temporary environments (features, previews) are small squares off their
 * station. The colours are the same in every console, so a lane reads the same in admin and in the
 * platform console; each has a light and a dark value, both 3:1 against the surface.</p>
 */
export const LANE_COLORS: Record<string, readonly [light: string, dark: string]> = {
  harbor: ['#3E5BB5', '#8EA6F0'],
  lagoon: ['#0E7F84', '#5CC9CD'],
  ochre: ['#A96A08', '#E5B04F'],
  heath: ['#7D4A9C', '#C39AE0'],
  fern: ['#4F7F2A', '#9CCB6E'],
  slate: ['#56657A', '#A3B1C4'],
};

/** Sets `--lane` for everything inside: pair with {@link laneVars}. Unknown colours fall back to harbor. */
export function laneStyle(color?: string | null): React.CSSProperties {
  const [light, dark] = LANE_COLORS[color ?? ''] ?? LANE_COLORS.harbor;
  return { '--lane-l': light, '--lane-d': dark } as React.CSSProperties;
}

/** The classes that pick the lane's light or dark value: put on the element given {@link laneStyle}. */
export const laneVars = '[--lane:var(--lane-l)] dark:[--lane:var(--lane-d)]';

/** One station: a stage (circle) or a temporary environment (square). */
export function LaneStationMark({
  current,
  live,
  pending,
  temporary,
  size = 'md',
  className,
}: {
  current?: boolean;
  live?: boolean;
  /** Still being set up: dashed. */
  pending?: boolean;
  temporary?: boolean;
  size?: 'sm' | 'md';
  className?: string;
}) {
  return (
    <span
      aria-hidden
      className={cn(
        'inline-block shrink-0 border-2 border-[color:var(--lane)]',
        temporary ? 'rounded-[2px]' : 'rounded-full',
        size === 'sm' ? (temporary ? 'h-2 w-2' : 'h-2.5 w-2.5') : temporary ? 'h-2.5 w-2.5' : 'h-3.5 w-3.5',
        current ? 'bg-[color:var(--lane)]' : 'bg-background',
        pending && 'border-dashed',
        live && 'ring-2 ring-[color:var(--lane)] ring-offset-2 ring-offset-background',
        className,
      )}
    />
  );
}

export interface LaneStation {
  id: string;
  name: string;
  current?: boolean;
  live?: boolean;
  pending?: boolean;
  /** For screen readers: "development, stage 1 of 3 in Website lane, current". */
  label?: string;
}

/**
 * A lane's stages left to right. `sm` draws stations only (the top bar's switcher); `md` names
 * them beneath; with `onSelect` each station is a button.
 */
export function LaneTrack({
  color,
  stations,
  size = 'md',
  onSelect,
  className,
  label,
}: {
  color?: string | null;
  stations: LaneStation[];
  size?: 'sm' | 'md';
  onSelect?: (station: LaneStation) => void;
  className?: string;
  /** The lane, for screen readers. */
  label?: string;
}) {
  const line = 'h-0.5 flex-1 bg-[color:var(--lane)]';
  return (
    <ol
      aria-label={label}
      style={laneStyle(color)}
      className={cn(laneVars, 'flex min-w-0 items-start', className)}
    >
      {stations.map((station, i) => {
        const mark = (
          <span className={cn('flex w-full items-center', size === 'sm' ? 'h-4' : 'h-6')}>
            <span className={cn(line, i === 0 && 'invisible')} />
            <LaneStationMark current={station.current} live={station.live} pending={station.pending} size={size} />
            <span className={cn(line, i === stations.length - 1 && 'invisible')} />
          </span>
        );
        const name =
          size === 'md' ? (
            <span className={cn('max-w-full truncate px-1 text-xs', station.current ? 'font-medium text-foreground' : 'text-muted-foreground')}>
              {station.name}
            </span>
          ) : null;
        return (
          <li
            key={station.id}
            className={cn('flex min-w-0 flex-col items-center', size === 'sm' ? 'w-4' : 'min-w-14 flex-1')}
            aria-current={station.current ? 'location' : undefined}
          >
            {onSelect ? (
              <button
                type="button"
                onClick={() => onSelect(station)}
                aria-label={station.label ?? station.name}
                className="flex w-full flex-col items-center rounded-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
              >
                {mark}
                {name}
              </button>
            ) : (
              <>
                {mark}
                {name}
                {station.label ? <span className="sr-only">{station.label}</span> : null}
              </>
            )}
          </li>
        );
      })}
    </ol>
  );
}
