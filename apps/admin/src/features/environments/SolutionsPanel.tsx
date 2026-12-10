import { Boxes, Plus, Star } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Badge,
  Button,
  Card,
  CardContent,
  Checkbox,
  Input,
  Label,
  LoadFailed,
  SectionHeader,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  toastApiError,
} from '@dcms/ui';
import { followJob } from '../jobs/wait';
import { type Environment, type Solution, useSolutionItems, useSolutionMutations, useSolutions } from './api';
import { CreatePublisher, ImportPackage, PackageActions, PublisherPicker } from './PackagesPanel';

/**
 * Solutions (ADR 0045) as this environment holds them: which are installed here, which one new
 * items join, what each owns here (and moving an item to another), its pipeline into here, and
 * making a new one. Each solution's changes and deployments are the page's other tabs, picked above.
 */
export function SolutionsPanel({
  here,
  all,
  canManage,
  canCommit,
  onOpen,
}: {
  here: Environment;
  all: Environment[];
  canManage: boolean;
  canCommit: boolean;
  onOpen: (solution: Solution) => void;
}) {
  const { t } = useTranslation();
  const solutions = useSolutions();
  const m = useSolutionMutations();
  const track = (jobId: string, kind: string) =>
    followJob(t, jobId, { loading: t(`jobs.kinds.${kind}.title`), success: t('jobs.status.Succeeded') }).catch(() => undefined);
  const [name, setName] = useState('');
  const [display, setDisplay] = useState('');
  const fail = (err: unknown) => toastApiError(err, t);

  if (solutions.isError) return <LoadFailed onRetry={() => void solutions.refetch()} />;
  const list = solutions.data?.solutions ?? [];
  const preferred = solutions.data?.preferred ?? null;
  const installed = list.filter((s) => s.installedHere);

  return (
    <div className="flex flex-col gap-6">
      <SectionHeader title={t('deployments.solutions.title')} description={t('deployments.solutions.hint')} />
      <div className="flex flex-col gap-3">
        {list.map((s) => {
          const isPreferred = s.isMain ? preferred === null : preferred === s.id;
          return (
            <Card key={s.id}>
              <CardContent className="flex flex-col gap-3 pt-6">
                <div className="flex flex-wrap items-center gap-2">
                  <Boxes className="h-4 w-4 text-muted-foreground" aria-hidden />
                  <span className="font-semibold">{s.displayName}</span>
                  <code className="text-xs text-muted-foreground [overflow-wrap:anywhere]">{s.repository ?? s.uniqueName}</code>
                  {isPreferred ? (
                    <Badge tone="secondary">
                      <Star className="h-3 w-3" aria-hidden /> {t('deployments.solutions.preferred')}
                    </Badge>
                  ) : null}
                  {!s.installedHere ? <Badge tone="outline">{t('deployments.solutions.notHere')}</Badge> : null}
                  <span className="flex-1" />
                  {s.installedHere ? (
                    <Button size="sm" variant="outline" onClick={() => onOpen(s)}>
                      {t('deployments.solutions.open')}
                    </Button>
                  ) : null}
                  {canManage && s.installedHere && !isPreferred ? (
                    <Button size="sm" variant="ghost" disabled={m.prefer.isPending}
                      onClick={() => m.prefer.mutate(s.isMain ? null : s.id, { onError: fail })}>
                      {t('deployments.solutions.makePreferred')}
                    </Button>
                  ) : null}
                  {canManage && !s.installedHere ? (
                    <Button size="sm" disabled={m.install.isPending} onClick={() => m.install.mutate({ id: s.id }, { onSuccess: ({ jobId }) => void track(jobId, 'solutionsInstall'), onError: fail })}>
                      {t('deployments.solutions.install', { name: here.name })}
                    </Button>
                  ) : null}
                </div>
                {s.description ? <p className="text-sm text-muted-foreground">{s.description}</p> : null}
                {s.installedHere ? (
                  <>
                    {!s.isMain && canManage ? <Pipeline solution={s} here={here} all={all} /> : null}
                    {!s.isMain && canManage ? <PublisherPicker solution={s} /> : null}
                    {!s.isMain && canManage ? <PackageActions solution={s} here={here} /> : null}
                    <Items solution={s} targets={installed.filter((o) => o.id !== s.id)} canMove={canCommit} />
                  </>
                ) : null}
              </CardContent>
            </Card>
          );
        })}
      </div>

      {canManage ? <ImportPackage here={here} all={all} /> : null}
      {canManage ? <CreatePublisher /> : null}

      {canManage ? (
        <form
          className="flex flex-col gap-2 sm:flex-row sm:items-end"
          onSubmit={(e) => {
            e.preventDefault();
            m.create.mutate(
              { uniqueName: name.trim(), displayName: display.trim() || undefined },
              { onSuccess: ({ jobId }) => (setName(''), setDisplay(''), void track(jobId, 'solutionsCreate')), onError: fail },
            );
          }}
        >
          <div className="flex flex-1 flex-col gap-1">
            <Label htmlFor="solution-name">{t('deployments.solutions.uniqueName')}</Label>
            <Input id="solution-name" value={name} maxLength={63} placeholder="hr" onChange={(e) => setName(e.target.value)} />
          </div>
          <div className="flex flex-1 flex-col gap-1">
            <Label htmlFor="solution-display">{t('deployments.solutions.displayName')}</Label>
            <Input id="solution-display" value={display} maxLength={200} onChange={(e) => setDisplay(e.target.value)} />
          </div>
          <Button type="submit" disabled={!name.trim() || m.create.isPending}>
            <Plus className="h-4 w-4" /> {t('deployments.solutions.create')}
          </Button>
        </form>
      ) : null}
    </div>
  );
}

/** Which environments this solution deploys into this one from: its own pipeline, not the environment's. */
function Pipeline({ solution, here, all }: { solution: Solution; here: Environment; all: Environment[] }) {
  const { t } = useTranslation();
  const m = useSolutionMutations();
  const install = solution.installs.find((i) => i.environmentId === here.id);
  const candidates = all.filter((e) => e.id !== here.id && solution.installs.some((i) => i.environmentId === e.id));
  if (!install || candidates.length === 0) return null;
  return (
    <fieldset className="flex flex-col gap-1.5">
      <legend className="text-sm font-medium">{t('deployments.solutions.takesFrom', { name: here.name })}</legend>
      {candidates.map((e) => (
        <label key={e.id} className="flex items-center gap-2 text-sm">
          <Checkbox
            checked={install.promotesFrom.includes(e.id)}
            disabled={m.pipeline.isPending}
            onCheckedChange={(on) =>
              m.pipeline.mutate(
                {
                  solution: solution.id,
                  promotesFrom: on ? [...install.promotesFrom, e.id] : install.promotesFrom.filter((x) => x !== e.id),
                },
                { onError: (err) => toastApiError(err, t) },
              )
            }
          />
          {e.name}
        </label>
      ))}
    </fieldset>
  );
}

/** What the solution owns here, each movable to another solution installed here. */
function Items({ solution, targets, canMove }: { solution: Solution; targets: Solution[]; canMove: boolean }) {
  const { t } = useTranslation();
  const items = useSolutionItems(solution.id);
  const m = useSolutionMutations();
  if (items.isError) return <LoadFailed onRetry={() => void items.refetch()} />;
  const list = items.data ?? [];
  return (
    <details>
      <summary className="cursor-pointer text-sm">{t('deployments.solutions.items', { count: list.length })}</summary>
      <ul className="mt-2 flex flex-col gap-1.5">
        {list.map((item) => (
          <li key={item.id} className="flex flex-wrap items-center gap-2 text-sm">
            <Badge tone="outline">{t(`deployments.kinds.${item.kind}`, { defaultValue: item.kind })}</Badge>
            <span className="min-w-0 flex-1 [overflow-wrap:anywhere]">{item.label}</span>
            {canMove && targets.length > 0 ? (
              <Select
                value=""
                onValueChange={(to) =>
                  m.move.mutate(
                    { solution: to, items: [`${item.kind}/${item.key}`] },
                    {
                      onSuccess: ({ jobId }) =>
                        void followJob(t, jobId, { loading: t('jobs.kinds.solutionsMove.title'), success: t('jobs.status.Succeeded') }).catch(() => undefined),
                      onError: (err) => toastApiError(err, t),
                    },
                  )
                }
              >
                <SelectTrigger className="h-8 w-44" aria-label={t('deployments.solutions.moveTo', { name: item.label })}>
                  <SelectValue placeholder={t('deployments.solutions.moveToShort')} />
                </SelectTrigger>
                <SelectContent>
                  {targets.map((s) => (
                    <SelectItem key={s.id} value={s.id}>
                      {s.displayName}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            ) : null}
          </li>
        ))}
      </ul>
    </details>
  );
}
