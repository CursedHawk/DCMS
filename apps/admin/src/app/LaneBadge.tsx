import { useTranslation } from 'react-i18next';
import { cn, LaneStationMark, laneStyle, laneVars } from '@dcms/ui';
import { useEnvironments } from '../features/environments/api';
import { placeOf } from '../features/environments/lanes';
import { getCurrentEnvironment } from '../tenants';

/**
 * Where you are working, in one chip (ADR 0046): the focus-mode editors' stand-in for the
 * working-context strip they have no room for. Nothing in a workspace with production alone.
 */
export function LaneBadge({ className }: { className?: string }) {
  const { t } = useTranslation();
  const environments = useEnvironments();
  const place = placeOf(environments.data, getCurrentEnvironment() ?? 'production');
  if (!environments.data?.enabled || !place) return null;
  const { view, env, stage, index, count, temporary, live } = place;
  const where = temporary
    ? t('lanes.temporaryOf', { name: env.name, stage: stage.name })
    : t('lanes.stageOf', { name: env.name, index: index + 1, count });
  return (
    <span
      style={laneStyle(view.lane.color)}
      className={cn(laneVars, 'inline-flex min-w-0 shrink items-center gap-1.5 rounded-md border border-[color:var(--lane)]/50 bg-[color:var(--lane)]/10 px-2 py-0.5 text-xs', className)}
      title={`${t('lanes.lane', { name: view.lane.name })}: ${where}`}
    >
      <LaneStationMark current live={live} temporary={temporary} size="sm" />
      <span className="truncate">{env.name}</span>
      <span className="sr-only">{`${t('lanes.lane', { name: view.lane.name })}: ${where}`}</span>
    </span>
  );
}
