import { Check, ChevronDown, PackagePlus } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { useNavigate } from '@tanstack/react-router';
import {
  Button,
  cn,
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
  LaneTrack,
  laneStyle,
  laneVars,
  toast,
  usePermissions,
} from '@dcms/ui';
import { joinedBy, useEnvironments, useSolutionMutations, useSolutions } from '../features/environments/api';
import { placeOf } from '../features/environments/lanes';
import { solutionPath } from '../features/solutions/model';
import { can, Perm } from '../lib/permissions';
import { getCurrentEnvironment } from '../tenants';

/**
 * Where you are working (ADR 0046), under the top bar: the lane, the stage on its line, and which
 * solution what you make here joins. Absent in a workspace with production alone and no solutions.
 */
// Typed routes do not list the code-split solutions routes.
const SOLUTIONS: string = '/solutions';

export function WorkingContext() {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const environments = useEnvironments();
  const current = getCurrentEnvironment() ?? 'production';
  const me = usePermissions();
  const canManage = can(me, Perm.EnvironmentsManage);
  const solutions = useSolutions(!!environments.data && (canManage || can(me, Perm.EnvironmentsPromote)));
  const m = useSolutionMutations();
  const place = placeOf(environments.data, current);
  const list = solutions.data?.solutions ?? [];
  if (!place || (!environments.data?.enabled && list.length <= 1)) return null;

  const { view, env, stage, index, count, temporary, live } = place;
  const here = list.filter((s) => s.isMain || s.installedHere);
  const joins = joinedBy(solutions.data);
  const joinsName = (s: (typeof list)[number] | undefined) => (!s || s.isMain ? t('lanes.main') : s.displayName);

  return (
    <div
      style={laneStyle(view.lane.color)}
      className={cn(laneVars, 'flex flex-wrap items-center gap-x-4 gap-y-1 border-b border-t-[3px] border-t-[color:var(--lane)] bg-background px-4 py-1.5 text-sm sm:px-6')}
      aria-label={t('lanes.workingIn')}
      role="region"
    >
      <span className="flex min-w-0 items-center gap-3">
        <span className="hidden font-medium sm:inline">{t('lanes.lane', { name: view.lane.name })}</span>
        <LaneTrack
          color={view.lane.color}
          size="sm"
          className="hidden sm:flex"
          label={t('lanes.lane', { name: view.lane.name })}
          stations={view.stages.map((s, i) => ({
            id: s.id,
            name: s.name,
            current: s.id === stage.id,
            live: i === view.stages.length - 1,
            pending: s.ready === false,
          }))}
        />
        <span className="min-w-0 truncate">
          {temporary
            ? t('lanes.temporaryOf', { name: env.name, stage: stage.name })
            : t('lanes.stageOf', { name: env.name, index: index + 1, count })}
        </span>
        {live && !temporary ? <span className="hidden text-muted-foreground md:inline">{t('lanes.liveNote')}</span> : null}
      </span>

      <span className="ml-auto flex min-w-0 items-center gap-1.5">
        <span className="shrink-0 text-muted-foreground">{t('lanes.newItemsJoin')}</span>
        {canManage ? (
          <DropdownMenu>
            <DropdownMenuTrigger asChild>
              <Button variant="ghost" size="sm" className="h-7 min-w-0 max-w-[50vw] gap-1 px-2 font-medium sm:max-w-xs" aria-label={t('lanes.newItemsJoinPick', { name: joinsName(joins) })}>
                <span className="truncate">{joinsName(joins)}</span>
                <ChevronDown className="h-3.5 w-3.5 opacity-60" aria-hidden />
              </Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent align="end" className="w-64">
              <DropdownMenuLabel className="text-xs font-normal text-muted-foreground">{t('lanes.newItemsHint', { name: env.name })}</DropdownMenuLabel>
              {here.map((s) => (
                <DropdownMenuItem
                  key={s.id}
                  onSelect={() =>
                    m.prefer.mutate(s.isMain ? null : s.id, {
                      onSuccess: () => toast.success(t('lanes.newItemsSet', { name: joinsName(s) })),
                      onError: (e) => toast.error(e instanceof Error ? e.message : String(e)),
                    })
                  }
                >
                  <Check className={cn('h-4 w-4', s.id !== joins?.id && 'invisible')} aria-hidden />
                  {joinsName(s)}
                </DropdownMenuItem>
              ))}
              <DropdownMenuSeparator />
              <DropdownMenuItem onSelect={() => void navigate({ to: SOLUTIONS })}>
                <PackagePlus className="h-4 w-4" aria-hidden />
                {t('lanes.installHere')}
              </DropdownMenuItem>
            </DropdownMenuContent>
          </DropdownMenu>
        ) : joins ? (
          <button type="button" className="min-w-0 truncate font-medium underline-offset-4 hover:underline" onClick={() => {
              const to: string = solutionPath(joins);
              void navigate({ to });
            }}>
            {joinsName(joins)}
          </button>
        ) : null}
      </span>
    </div>
  );
}
