import { ChevronsUpDown, GitCommitHorizontal, Route } from 'lucide-react';
import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useNavigate } from '@tanstack/react-router';
import { Button, cn, LaneStationMark, laneStyle, laneVars, Popover, PopoverContent, PopoverTrigger } from '@dcms/ui';
import { type Environment, useEnvironments } from '../features/environments/api';
import { lanesOf, placeOf } from '../features/environments/lanes';
import { useMyPermissions } from '../lib/permissions';
import { getCurrentEnvironment, switchEnvironment } from '../tenants';

/**
 * Which environment of the workspace this console is working in, and one click to another (ADR 0028,
 * lanes ADR 0046). The trigger names the environment on its lane's colour; the list is grouped by
 * lane, each a line of stations front to live, temporary environments under the stage they branched
 * from. Absent while the workspace has production alone.
 */
export function EnvironmentSwitcher() {
  const { t } = useTranslation();
  const environments = useEnvironments();
  const me = useMyPermissions(true);
  const [open, setOpen] = useState(false);
  const navigate = useNavigate();
  const current = getCurrentEnvironment() ?? 'production';
  const list = environments.data?.environments ?? [];
  const active = list.find((e) => e.name === current);

  // The selection lives in localStorage and outlives the environment, and the caller's role in it:
  // move to one they can open -- production first -- with a full load, as every switch does.
  useEffect(() => {
    const all = environments.data?.environments;
    if (!all || !me.data || me.data.isSuperAdmin) return;
    if (all.find((e) => e.name === current)?.isMember) return;
    const next = all.find((e) => e.isProduction && e.isMember) ?? all.find((e) => e.isMember);
    if (next && next.name !== current) switchEnvironment(next.name);
  }, [environments.data, me.data, current]);

  if (!environments.data?.enabled || !active) return null;
  const place = placeOf(environments.data, current);
  const visible = (e: Environment) => e.isMember || !!me.data?.isSuperAdmin;
  const go = (to: string) => {
    setOpen(false);
    void navigate({ to });
  };

  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button
          variant="outline"
          size="sm"
          style={laneStyle(place?.view.lane.color)}
          className={cn(laneVars, 'min-w-0 shrink gap-1.5 border-[color:var(--lane)]/50 bg-[color:var(--lane)]/10 hover:bg-[color:var(--lane)]/15')}
          aria-label={t('environments.switch', { name: active.name })}
        >
          <LaneStationMark current live={place?.live} temporary={place?.temporary} size="sm" />
          <span className="truncate">{active.name}</span>
          <ChevronsUpDown className="h-3.5 w-3.5 shrink-0 opacity-60" aria-hidden />
        </Button>
      </PopoverTrigger>
      <PopoverContent align="start" className="max-h-[70vh] w-72 overflow-y-auto p-1.5">
        {lanesOf(environments.data).map(({ lane, stages, temporary }) => {
          const rows = stages.flatMap((stage, i) => [
            { env: stage, temporary: false, live: i === stages.length - 1, last: i === stages.length - 1 },
            ...(temporary.get(stage.id) ?? []).map((env) => ({ env, temporary: true, live: false, last: false })),
          ]).filter((r) => visible(r.env));
          if (rows.length === 0) return null;
          return (
            <section key={lane.id} style={laneStyle(lane.color)} className={cn(laneVars, 'py-1')} aria-label={t('lanes.lane', { name: lane.name })}>
              <p className="px-2 pb-0.5 text-xs font-medium text-muted-foreground">{t('lanes.lane', { name: lane.name })}</p>
              <ul>
                {rows.map(({ env, temporary: isTemporary, live }, i) => (
                  <li key={env.id}>
                    <button
                      type="button"
                      // Not until its copy is complete: whatever changed there now, the copy would write over.
                      disabled={env.ready === false}
                      onClick={() => {
                        setOpen(false);
                        if (env.name !== current) switchEnvironment(env.name);
                      }}
                      aria-current={env.name === current ? 'location' : undefined}
                      className="flex w-full items-stretch gap-2 rounded-sm px-2 text-left text-sm hover:bg-accent disabled:cursor-not-allowed disabled:opacity-60"
                    >
                      {/* The lane's line runs down through its stations; temporary ones hang off it. */}
                      <span aria-hidden className="relative flex w-4 shrink-0 justify-center">
                        <span className={cn('absolute inset-y-0 w-0.5 bg-[color:var(--lane)]', i === 0 && 'top-1/2', i === rows.length - 1 && 'bottom-1/2')} />
                        {isTemporary ? <span className="absolute left-1/2 top-1/2 w-2 border-t-2 border-dashed border-[color:var(--lane)]" /> : null}
                      </span>
                      <span className={cn('flex min-w-0 flex-1 items-center gap-2 py-1.5', isTemporary && 'pl-2')}>
                        <LaneStationMark current={env.name === current} live={live} pending={env.ready === false} temporary={isTemporary} />
                        <span className={cn('truncate', env.name === current && 'font-medium')}>{env.name}</span>
                        <span className="ml-auto shrink-0 text-xs text-muted-foreground">
                          {env.ready === false ? t('environments.settingUp') : live ? t('lanes.live') : isTemporary ? t('lanes.temporary') : null}
                        </span>
                      </span>
                    </button>
                  </li>
                ))}
              </ul>
            </section>
          );
        })}
        <div className="mt-1 flex flex-col border-t pt-1">
          <button type="button" onClick={() => go('/settings/environments')} className="flex w-full items-center gap-2 rounded-sm px-2 py-1.5 text-sm hover:bg-accent">
            <Route className="h-4 w-4" aria-hidden />
            {t('lanes.manage')}
          </button>
          <button type="button" onClick={() => go('/solutions')} className="flex w-full items-center gap-2 rounded-sm px-2 py-1.5 text-sm hover:bg-accent">
            <GitCommitHorizontal className="h-4 w-4" aria-hidden />
            {t('solutions.title')}
          </button>
        </div>
      </PopoverContent>
    </Popover>
  );
}
