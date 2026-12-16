import { ArrowRight, Lock } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { Badge, Button, Card, CardContent, Checkbox, Input, SectionHeader, toastApiError } from '@dcms/ui';
import { type Environment, type Solution, useGitSettingMutations, useSolutionMutations, useUpdateEnvironment } from '../environments/api';
import { type Stage, stagesOf } from './model';

/**
 * A solution's pipeline (ADR 0045): for each environment it is installed in, which environments
 * and branches deploy into it, what deploys there by itself, and how many approvals a deploy
 * request needs. Main's stages are the environments' own settings.
 */
export function PipelineTab({ solution, environments, canManage }: { solution: Solution; environments: Environment[]; canManage: boolean }) {
  const { t } = useTranslation();
  const stages = stagesOf(solution, environments);
  return (
    <div className="flex flex-col gap-4">
      <SectionHeader title={t('solutions.pipeline.title')} description={t(solution.isMain ? 'solutions.pipeline.mainHint' : 'solutions.pipeline.hint')} />
      {stages.length === 0 ? <p className="text-sm text-muted-foreground">{t('solutions.notInstalled')}</p> : null}
      {stages.length > 0 ? <Previews solution={solution} canManage={canManage} /> : null}
      <div className="grid grid-cols-1 gap-4 xl:grid-cols-2">
        {stages.map((s) => (
          <StageCard key={s.environment.id} solution={solution} stage={s} others={stages.filter((o) => o.environment.id !== s.environment.id && (o.environment.laneId === s.environment.laneId || s.promotesFrom.includes(o.environment.id)))} canManage={canManage} />
        ))}
      </div>
    </div>
  );
}

function StageCard({ solution, stage, others, canManage }: { solution: Solution; stage: Stage; others: Stage[]; canManage: boolean }) {
  const { t } = useTranslation();
  const updateEnvironment = useUpdateEnvironment();
  const { pipeline } = useSolutionMutations();
  const [from, setFrom] = useState(stage.promotesFrom);
  const [branches, setBranches] = useState(stage.branchSources);
  const [auto, setAuto] = useState(stage.autoDeployFrom);
  const [approvals, setApprovals] = useState(String(stage.requiredApprovals));
  const pending = updateEnvironment.isPending || pipeline.isPending;
  const e = stage.environment;
  const done = { onSuccess: () => toast.success(t('solutions.pipeline.saved', { name: e.name })), onError: (err: unknown) => toastApiError(err, t) };
  const body = { promotesFrom: from, branchSources: branches.trim(), autoDeployFrom: auto.trim(), requiredApprovals: Number(approvals) || 0 };
  return (
    <Card>
      <CardContent className="flex flex-col gap-4 pt-6">
        <div className="flex flex-wrap items-center gap-2">
          <span className="text-sm text-muted-foreground">
            {stage.promotesFrom.length > 0
              ? others.filter((o) => stage.promotesFrom.includes(o.environment.id)).map((o) => o.environment.name).join(', ')
              : t('solutions.pipeline.noSource')}
          </span>
          <ArrowRight className="h-4 w-4 text-muted-foreground" aria-hidden />
          <Badge tone={e.isProduction ? 'destructive' : 'secondary'}>{e.name}</Badge>
          {stage.version ? <Badge tone="outline" className="font-mono">v{stage.version}</Badge> : null}
          {stage.head ? <span className="font-mono text-xs text-muted-foreground">{stage.head.slice(0, 8)}</span> : null}
          {stage.managed ? (
            <Badge tone="outline">
              <Lock className="h-3 w-3" aria-hidden /> {t('solutions.managed')}
            </Badge>
          ) : null}
        </div>
        <form
          className="flex flex-col gap-3"
          onSubmit={(ev) => {
            ev.preventDefault();
            if (solution.isMain) updateEnvironment.mutate({ id: e.id, ...body }, done);
            else pipeline.mutate({ solution: solution.id, environment: e.name, ...body }, done);
          }}
        >
          <fieldset className="flex flex-col gap-1.5" disabled={!canManage}>
            <legend className="mb-1 text-sm font-medium">{t('solutions.pipeline.from')}</legend>
            {others.length === 0 ? <p className="text-xs text-muted-foreground">{t('solutions.pipeline.onlyStage')}</p> : null}
            {others.map((o) => (
              <label key={o.environment.id} className="flex items-center gap-2 text-sm">
                <Checkbox
                  checked={from.includes(o.environment.id)}
                  onCheckedChange={(on) => setFrom(on ? [...from, o.environment.id] : from.filter((x) => x !== o.environment.id))}
                />
                {o.environment.name}
              </label>
            ))}
          </fieldset>
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-[1fr_1fr_7rem]">
            <label className="flex flex-col gap-1 text-sm">
              {t('environments.git.branchSources')}
              <Input className="font-mono" placeholder="feature/*" value={branches} disabled={!canManage} onChange={(ev) => setBranches(ev.target.value)} />
            </label>
            <label className="flex flex-col gap-1 text-sm">
              {t('environments.git.autoDeployFrom')}
              <Input className="font-mono" placeholder="development" value={auto} disabled={!canManage} onChange={(ev) => setAuto(ev.target.value)} />
            </label>
            <label className="flex flex-col gap-1 text-sm">
              {t('environments.git.requiredApprovals')}
              <Input type="number" min={0} max={10} value={approvals} disabled={!canManage} onChange={(ev) => setApprovals(ev.target.value)} />
            </label>
          </div>
          {canManage ? (
            <div>
              <Button type="submit" variant="outline" size="sm" disabled={pending}>
                {t('environments.git.save')}
              </Button>
            </div>
          ) : null}
        </form>
      </CardContent>
    </Card>
  );
}

/** Which branches of the solution's repository get a preview environment when pushed (part 2); main's are the workspace's. */
function Previews({ solution, canManage }: { solution: Solution; canManage: boolean }) {
  const { t } = useTranslation();
  const { update } = useSolutionMutations();
  const { previews } = useGitSettingMutations();
  const [patterns, setPatterns] = useState(solution.previewBranches ?? '');
  const pending = update.isPending || previews.isPending;
  const done = { onSuccess: () => toast.success(t('solutions.pipeline.previewsSaved')), onError: (err: unknown) => toastApiError(err, t) };
  return (
    <Card>
      <CardContent className="flex flex-col gap-2 pt-6">
        <label htmlFor="preview-branches" className="text-sm font-medium">
          {t('environments.git.previewBranches')}
        </label>
        <p className="text-xs text-muted-foreground">{t('environments.git.previewHint')}</p>
        <div className="flex flex-col gap-2 sm:flex-row">
          <Input
            id="preview-branches"
            className="font-mono sm:flex-1"
            value={patterns}
            placeholder="feature/*"
            disabled={!canManage}
            onChange={(e) => setPatterns(e.target.value)}
          />
          {canManage ? (
            <Button
              variant="outline"
              disabled={pending || patterns.trim() === (solution.previewBranches ?? '')}
              onClick={() =>
                solution.isMain ? previews.mutate(patterns.trim(), done) : update.mutate({ id: solution.id, previewBranches: patterns.trim() }, done)
              }
            >
              {t('common.save')}
            </Button>
          ) : null}
        </div>
      </CardContent>
    </Card>
  );
}
