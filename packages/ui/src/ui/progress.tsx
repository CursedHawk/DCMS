import { cn } from '../cn';

/**
 * Progress bar. `value` is 0–1; anything outside is clamped, so a caller can pass a
 * raw `loaded / total` without guarding it. Null is work of unknown size: a bar that moves.
 */
export function Progress({
  value,
  className,
  label,
}: {
  value: number | null;
  className?: string;
  label?: string;
}) {
  const pct = value === null ? undefined : Math.round(Math.min(1, Math.max(0, value)) * 100);
  return (
    <div
      role="progressbar"
      aria-valuenow={pct}
      aria-valuemin={0}
      aria-valuemax={100}
      aria-label={label}
      className={cn('h-1.5 w-full overflow-hidden rounded-full bg-muted', className)}
    >
      <div
        className={cn('h-full rounded-full bg-primary', pct === undefined ? 'dcms-indeterminate w-2/5' : 'transition-[width] duration-150 ease-out')}
        style={pct === undefined ? undefined : { width: `${pct}%` }}
      />
    </div>
  );
}
