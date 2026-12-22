import { useQueries } from '@tanstack/react-query';
import { Link, useParams } from '@tanstack/react-router';
import { AlertCircle, ArrowLeft, ArrowRight, Boxes, GitBranch, GitPullRequest, Inbox, Lock, Package, Tag } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Badge,
  Button,
  Callout,
  Card,
  CardContent,
  CenteredSpinner,
  EmptyState,
  LoadFailed,
  Page,
  PageHeader,
  SectionHeader,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  SelectGroup,
  SelectLabel,
  Tabs,
  TabsContent,
  TabsList,
  TabsTrigger,
  cn,
  toastApiError,
  usePermissions,
} from '@dcms/ui';
import { can, Perm } from '../../lib/permissions';
import { useTabParam } from '../../lib/useTabParam';
import { getCurrentEnvironment, switchEnvironment } from '../../tenants';
import { followJob } from '../jobs/wait';
import {
  type Environment,
  pendingQuery,
  type Solution,
  SolutionScope,
  useConfigBranches,
  useDeployRequests,
  useEnvironments,
  useHistory,
  useSolutionMutations,
  useSolutions,
  useSolutionVersions,
  useUnpublished,
} from '../environments/api';
import { Branches, Requests } from './branches';
import { ItemsTab } from './items';
import { inOrder, stagesOf } from './model';
import { lanesOf } from '../environments/lanes';
import { PipelineTab } from './pipeline';
import { HistoryRow, MigrationHeading, PendingFrom, Unpublished } from './review';
import { SettingsTab } from './settings';
import { VersionsTab } from './versions';

const SOLUTIONS: string = '/solutions';
const TABS = ['overview', 'changes', 'history', 'versions', 'branches', 'deploy', 'pipeline', 'items', 'settings'] as const;
type TabId = (typeof TABS)[number];
/** What a solution not installed in the environment on the page still shows. */
const NOT_HERE: readonly TabId[] = ['overview', 'versions', 'pipeline', 'settings'];

/**
 * One solution (ADR 0045 part 2), Main included: everything about its versions in one place --
 * what changed and its commit, history, versions, branches and deploy requests, what waits to
 * deploy into the environment on the page, its pipeline, what it owns, its settings.
 */
export function SolutionPage() {
  const { t } = useTranslation();
  const { solutionId } = useParams({ strict: false }) as { solutionId: string };
  const environments = useEnvironments();
  const solutions = useSolutions(!!environments.data?.enabled);

  if (environments.isLoading || (environments.data?.enabled && solutions.isLoading)) return <CenteredSpinner />;
  if (environments.isError) return <LoadFailed onRetry={() => void environments.refetch()} />;
  if (solutions.isError) return <LoadFailed onRetry={() => void solutions.refetch()} />;
  const solution = solutions.data?.solutions.find((s) => (solutionId === 'main' ? s.isMain : s.id === solutionId));
  if (!environments.data?.enabled || !solution) {
    return (
      <Page>
        <PageHeader title={t('solutions.title')} />
        <EmptyState
          icon={Boxes}
          title={t(environments.data?.enabled ? 'solutions.notFound' : 'deployments.off')}
          action={
            <Link to={SOLUTIONS} className="text-sm underline underline-offset-4">
              {t('solutions.back')}
            </Link>
          }
        />
      </Page>
    );
  }
  const preferred = solution.isMain ? solutions.data!.preferred === null : solutions.data!.preferred === solution.id;
  return (
    <SolutionScope.Provider value={solution.isMain ? null : solution.id}>
      <SolutionView
        solution={solution}
        others={solutions.data!.solutions.filter((s) => s.id !== solution.id)}
        all={environments.data.environments}
        preferred={preferred}
      />
    </SolutionScope.Provider>
  );
}

function SolutionView({ solution, others, all, preferred }: { solution: Solution; others: Solution[]; all: Environment[]; preferred: boolean }) {
  const { t } = useTranslation();
  const me = usePermissions();
  const canManage = can(me, Perm.EnvironmentsManage);
  const canPromote = can(me, Perm.EnvironmentsPromote);
  const current = getCurrentEnvironment() ?? 'production';
  const here = all.find((e) => e.name === current);
  const stages = stagesOf(solution, inOrder(all));
  const stage = stages.find((s) => s.environment.id === here?.id);
  const installedHere = !!stage;
  const inGit = !!stage?.head;
  const [tab, setTab] = useTabParam('tab', TABS, 'overview');
  const shown = installedHere ? TABS : NOT_HERE;
  const active: TabId = shown.includes(tab) ? tab : 'overview';

  // Who deploys into the environment on the page, in this solution's pipeline; and where it goes next.
  const sources = here && stage ? stages.filter((s) => stage.promotesFrom.includes(s.environment.id)).map((s) => s.environment) : [];
  const targets = here ? stages.filter((s) => s.promotesFrom.includes(here.id)).map((s) => s.environment) : [];
  const unpublished = useUnpublished(canManage && installedHere);
  const pendings = useQueries({ queries: (canPromote && installedHere ? sources : []).map((s) => pendingQuery(s.id, solution.isMain ? null : solution.id)) });
  const waiting = pendings.reduce((n, q) => n + (q.data?.length ?? 0), 0);
  const uncommitted = unpublished.data?.length ?? 0;
  const count = (n: number) => (n > 0 ? <Badge tone="secondary" className="ml-1.5">{n}</Badge> : null);

  return (
    <Page>
      <Link to={SOLUTIONS} className="mb-2 inline-flex items-center gap-1 text-sm text-muted-foreground hover:text-foreground">
        <ArrowLeft className="h-4 w-4" aria-hidden /> {t('solutions.title')}
      </Link>
      <PageHeader
        title={
          <span className="flex flex-wrap items-center gap-2">
            {solution.isMain ? <Boxes className="h-5 w-5" aria-hidden /> : <Package className="h-5 w-5" aria-hidden />}
            {solution.displayName}
            {stage?.version ? <Badge tone="outline" className="font-mono">v{stage.version}</Badge> : null}
            {stage?.managed ? (
              <Badge tone="outline">
                <Lock className="h-3 w-3" aria-hidden /> {t('solutions.managed')}
              </Badge>
            ) : null}
          </span>
        }
        description={solution.description ?? (solution.isMain ? t('solutions.mainDescription') : undefined)}
        actions={<EnvironmentPicker all={all} solution={solution} current={current} />}
      />
      {solution.repository ? <p className="-mt-2 mb-4 font-mono text-xs text-muted-foreground [overflow-wrap:anywhere]">{solution.repository}</p> : null}

      {!installedHere && here ? <NotInstalled solution={solution} here={here} canManage={canManage} /> : null}

      <Tabs value={active} onValueChange={setTab}>
        <TabsList className="max-w-full overflow-x-auto">
          <TabsTrigger value="overview">{t('solutions.tabs.overview')}</TabsTrigger>
          {shown.includes('changes') && canManage ? (
            <TabsTrigger value="changes">
              {t('solutions.tabs.changes')}
              {count(uncommitted)}
            </TabsTrigger>
          ) : null}
          {shown.includes('history') ? <TabsTrigger value="history">{t('solutions.tabs.history')}</TabsTrigger> : null}
          {!solution.isMain ? <TabsTrigger value="versions">{t('solutions.tabs.versions')}</TabsTrigger> : null}
          {shown.includes('branches') && inGit ? <TabsTrigger value="branches">{t('solutions.tabs.branches')}</TabsTrigger> : null}
          {shown.includes('deploy') ? (
            <TabsTrigger value="deploy">
              {t('solutions.tabs.deploy')}
              {count(waiting)}
            </TabsTrigger>
          ) : null}
          <TabsTrigger value="pipeline">{t('solutions.tabs.pipeline')}</TabsTrigger>
          {shown.includes('items') && canManage ? <TabsTrigger value="items">{t('solutions.tabs.items')}</TabsTrigger> : null}
          <TabsTrigger value="settings">{t('solutions.tabs.settings')}</TabsTrigger>
        </TabsList>

        <TabsContent value="overview">
          <Overview
            solution={solution}
            stages={stages}
            here={here}
            uncommitted={canManage ? uncommitted : 0}
            waiting={waiting}
            inGit={inGit}
            onTab={setTab}
          />
        </TabsContent>
        {installedHere && canManage ? (
          <TabsContent value="changes">
            <Unpublished targets={targets} inGit={inGit} />
          </TabsContent>
        ) : null}
        {installedHere ? (
          <TabsContent value="history">
            <History solution={solution} canPromote={canPromote} canManage={canManage} />
          </TabsContent>
        ) : null}
        {!solution.isMain ? (
          <TabsContent value="versions">
            <VersionsTab solution={solution} here={here} all={all} canManage={canManage} canDeploy={canPromote} />
          </TabsContent>
        ) : null}
        {installedHere && inGit && here ? (
          <TabsContent value="branches" className="flex flex-col gap-8">
            <Branches env={here} solution={solution} canStart={can(me, Perm.EnvironmentsCommit)} />
            <Requests env={here} />
          </TabsContent>
        ) : null}
        {installedHere && here ? (
          <TabsContent value="deploy">
            <Deploy solution={solution} here={here} sources={sources} canPromote={canPromote} inGit={inGit} />
          </TabsContent>
        ) : null}
        <TabsContent value="pipeline">
          <PipelineTab solution={solution} environments={inOrder(all)} canManage={canManage} />
        </TabsContent>
        {installedHere && canManage ? (
          <TabsContent value="items">
            <ItemsTab solution={solution} others={others} canMove={can(me, Perm.EnvironmentsManage)} />
          </TabsContent>
        ) : null}
        <TabsContent value="settings">
          <SettingsTab solution={solution} environments={inOrder(all)} here={here} preferred={preferred} canManage={canManage} />
        </TabsContent>
      </Tabs>
    </Page>
  );
}

/** Whose view the page shows: switching moves the whole console to that environment, as the top bar's switch does. */
function EnvironmentPicker({ all, solution, current }: { all: Environment[]; solution: Solution; current: string }) {
  const { t } = useTranslation();
  const environments = useEnvironments();
  const open = all.filter((e) => e.ready && e.isMember);
  if (open.length < 2) return null;
  const installed = (e: Environment) => solution.isMain || solution.installs.some((i) => i.environmentId === e.id);
  return (
    <Select value={current} onValueChange={(name) => switchEnvironment(name, window.location.pathname + window.location.search)}>
      <SelectTrigger className="w-full sm:w-64" aria-label={t('lanes.workingEnvironment')} title={t('lanes.workingEnvironmentHint')}>
        <SelectValue />
      </SelectTrigger>
      <SelectContent>
        {/* Lane by lane (ADR 0046): the same environment as the top bar's switch, which this moves too. */}
        {lanesOf(environments.data).map(({ lane, stages, temporary }) => {
          const rows = stages.flatMap((s) => [s, ...(temporary.get(s.id) ?? [])]).filter((e) => open.some((o) => o.id === e.id));
          return rows.length === 0 ? null : (
            <SelectGroup key={lane.id}>
              <SelectLabel>{t('lanes.lane', { name: lane.name })}</SelectLabel>
              {rows.map((e) => (
                <SelectItem key={e.id} value={e.name}>
                  {e.name}
                  {installed(e) ? '' : ` (${t('solutions.notInstalledShort')})`}
                </SelectItem>
              ))}
            </SelectGroup>
          );
        })}
      </SelectContent>
    </Select>
  );
}

function NotInstalled({ solution, here, canManage }: { solution: Solution; here: Environment; canManage: boolean }) {
  const { t } = useTranslation();
  const { install } = useSolutionMutations();
  return (
    <Callout tone="info" className="mb-4" title={t('solutions.notInstalledIn', { name: here.name })}>
      <div className="flex flex-wrap items-center gap-3">
        <span>{t('solutions.notInstalledHint')}</span>
        {canManage ? (
          <Button
            size="sm"
            disabled={install.isPending}
            onClick={() =>
              install.mutate(
                { id: solution.id, environment: here.id },
                {
                  onSuccess: ({ jobId }) =>
                    void followJob(t, jobId, { loading: t('jobs.kinds.solutionsInstall.title'), success: t('solutions.settings.installed', { name: here.name }) }).catch(
                      () => undefined,
                    ),
                  onError: (err) => toastApiError(err, t),
                },
              )
            }
          >
            {t('solutions.settings.install')}
          </Button>
        ) : null}
      </div>
    </Callout>
  );
}

/** The pipeline at a glance, what needs someone, and the latest history. */
function Overview({ solution, stages, here, uncommitted, waiting, inGit, onTab }: {
  solution: Solution;
  stages: ReturnType<typeof stagesOf>;
  here: Environment | undefined;
  uncommitted: number;
  waiting: number;
  inGit: boolean;
  onTab: (tab: string) => void;
}) {
  const { t } = useTranslation();
  const installedHere = stages.some((s) => s.environment.id === here?.id);
  const history = useHistory();
  const versions = useSolutionVersions(solution.isMain ? null : solution.id);
  const requests = useDeployRequests(here?.name ?? 'production');
  const branches = useConfigBranches(here?.name ?? 'production');
  const openRequests = installedHere && inGit ? (requests.data?.length ?? 0) : 0;
  const latest = versions.data?.reduce<string | null>((v, x) => (!v || x.createdAt > (versions.data!.find((y) => y.version === v)?.createdAt ?? '') ? x.version : v), null);
  const attention = [
    uncommitted > 0 && { icon: AlertCircle, text: t('solutions.overview.uncommitted', { count: uncommitted }), tab: 'changes' },
    waiting > 0 && { icon: Inbox, text: t('solutions.overview.waiting', { count: waiting }), tab: 'deploy' },
    openRequests > 0 && { icon: GitPullRequest, text: t('solutions.overview.requests', { count: openRequests }), tab: 'branches' },
  ].filter(Boolean) as { icon: typeof Inbox; text: string; tab: string }[];

  return (
    <div className="flex flex-col gap-6">
      <section className="flex flex-col gap-3">
        <SectionHeader title={t('solutions.overview.pipeline')} />
        {stages.length === 0 ? (
          <p className="text-sm text-muted-foreground">{t('solutions.notInstalled')}</p>
        ) : (
          <ol className="flex flex-col gap-2 sm:flex-row sm:flex-wrap sm:items-stretch">
            {stages.map((s, i) => (
              <li key={s.environment.id} className="flex items-center gap-2">
                {i === 0 ? null : stages[i - 1].environment.laneId === s.environment.laneId ? (
                  <ArrowRight className="hidden h-4 w-4 shrink-0 text-muted-foreground sm:block" aria-hidden />
                ) : (
                  // Another lane: nothing deploys across.
                  <span aria-hidden className="mx-1 hidden h-8 w-px shrink-0 bg-border sm:block" />
                )}
                <Card className={cn('min-w-[10rem] flex-1', s.environment.id === here?.id && 'border-primary')}>
                  <CardContent className="flex flex-col gap-1 p-3">
                    <span className="flex items-center gap-1.5 text-sm font-medium">
                      {s.environment.name}
                      {s.environment.isProduction ? <Badge tone="destructive">{t('solutions.overview.production')}</Badge> : null}
                    </span>
                    <span className="font-mono text-xs text-muted-foreground">
                      {s.version ? `v${s.version}` : null}
                      {s.version && s.head ? ' · ' : null}
                      {s.head ? s.head.slice(0, 8) : !s.version ? t('solutions.overview.noCommit') : null}
                    </span>
                    {s.requiredApprovals > 0 ? (
                      <span className="text-xs text-muted-foreground">{t('solutions.overview.approvals', { count: s.requiredApprovals })}</span>
                    ) : null}
                  </CardContent>
                </Card>
              </li>
            ))}
          </ol>
        )}
      </section>

      {installedHere ? (
        <section className="flex flex-col gap-3">
          <SectionHeader title={t('solutions.overview.attention')} />
          {attention.length === 0 ? (
            <p className="text-sm text-muted-foreground">{t('solutions.overview.allClear')}</p>
          ) : (
            <ul className="flex flex-col gap-2">
              {attention.map((a) => (
                <li key={a.tab}>
                  <button type="button" onClick={() => onTab(a.tab)} className="flex w-full items-center gap-2 rounded-md border p-3 text-left text-sm hover:bg-accent">
                    <a.icon className="h-4 w-4 text-muted-foreground" aria-hidden />
                    <span className="flex-1">{a.text}</span>
                    <ArrowRight className="h-4 w-4 text-muted-foreground" aria-hidden />
                  </button>
                </li>
              ))}
            </ul>
          )}
        </section>
      ) : null}

      <div className="grid grid-cols-1 gap-4 md:grid-cols-3">
        {!solution.isMain ? (
          <Stat icon={Tag} label={t('solutions.overview.latestVersion')} value={latest ? `v${latest}` : '—'} onClick={() => onTab('versions')} />
        ) : null}
        {installedHere && inGit ? (
          <Stat icon={GitBranch} label={t('solutions.overview.branches')} value={String(branches.data?.length ?? '—')} onClick={() => onTab('branches')} />
        ) : null}
        {installedHere ? (
          <Stat icon={Inbox} label={t('solutions.overview.deployments')} value={String(history.data?.length ?? '—')} onClick={() => onTab('history')} />
        ) : null}
      </div>

      {installedHere && (history.data?.length ?? 0) > 0 ? (
        <section className="flex flex-col gap-3">
          <SectionHeader
            title={t('solutions.overview.recent')}
            actions={
              <Button variant="ghost" size="sm" onClick={() => onTab('history')}>
                {t('solutions.overview.allHistory')}
              </Button>
            }
          />
          <Card>
            <CardContent className="divide-y p-0">
              {history.data!.slice(0, 5).map((m) => (
                <div key={m.migrationId + m.appliedAt} className="p-3">
                  <MigrationHeading migration={m} />
                </div>
              ))}
            </CardContent>
          </Card>
        </section>
      ) : null}
    </div>
  );
}

function Stat({ icon: Icon, label, value, onClick }: { icon: typeof Tag; label: string; value: string; onClick: () => void }) {
  return (
    <button type="button" onClick={onClick} className="flex items-center gap-3 rounded-md border p-4 text-left hover:bg-accent">
      <Icon className="h-5 w-5 text-muted-foreground" aria-hidden />
      <span className="flex flex-col">
        <span className="text-xs text-muted-foreground">{label}</span>
        <span className="font-mono text-lg">{value}</span>
      </span>
    </button>
  );
}

function History({ solution, canPromote, canManage }: { solution: Solution; canPromote: boolean; canManage: boolean }) {
  const { t } = useTranslation();
  const history = useHistory();
  const list = history.data ?? [];
  const latest = list.findIndex((x) => !x.rolledBackAt);
  return (
    <div className="flex flex-col gap-3">
      {history.isLoading ? <CenteredSpinner /> : null}
      {history.isError ? <LoadFailed onRetry={() => void history.refetch()} /> : null}
      {history.data && list.length === 0 ? <p className="text-sm text-muted-foreground">{t('deployments.noHistory')}</p> : null}
      {list.map((m, i) => (
        <HistoryRow
          key={m.migrationId + m.appliedAt}
          migration={m}
          latest={i === latest && !m.rolledBackAt}
          canRollBack={canPromote}
          canWithdraw={canManage}
          solutionId={solution.id}
        />
      ))}
    </div>
  );
}

/**
 * What can deploy into the environment on the page: each environment of this solution's pipeline
 * that feeds it, and on request a branch of its repository or one of its versions.
 */
function Deploy({ solution, here, sources, canPromote, inGit }: {
  solution: Solution;
  here: Environment;
  sources: Environment[];
  canPromote: boolean;
  inGit: boolean;
}) {
  const { t } = useTranslation();
  const branches = useConfigBranches(here.name);
  const versions = useSolutionVersions(solution.isMain ? null : solution.id);
  const [other, setOther] = useState('');
  if (!canPromote) return <p className="text-sm text-muted-foreground">{t('deployments.cannotDeploy')}</p>;
  const fromBranches = inGit ? (branches.data ?? []).filter((b) => b.deploysHere && !b.environment) : [];
  const fromVersions = (versions.data ?? []).filter((v) => !v.installedIn.includes(here.id));
  const picked = other.startsWith('branch:') ? { branch: other.slice(7) } : other.startsWith('version:') ? { version: other.slice(8) } : null;
  return (
    <div className="flex flex-col gap-8">
      {sources.length === 0 ? <p className="text-sm text-muted-foreground">{t('deployments.noSources', { name: here.name })}</p> : null}
      {sources.map((s) => (
        <PendingFrom key={s.id} source={{ from: s.id }} name={s.name} checkCodeOf={s.id} />
      ))}
      {fromBranches.length + fromVersions.length > 0 ? (
        <section className="flex flex-col gap-3">
          <SectionHeader title={t('solutions.deploy.otherTitle')} description={t('solutions.deploy.otherHint', { name: here.name })} />
          <Select value={other} onValueChange={setOther}>
            <SelectTrigger className="w-full sm:w-80" aria-label={t('solutions.deploy.pick')}>
              <SelectValue placeholder={t('solutions.deploy.pick')} />
            </SelectTrigger>
            <SelectContent>
              {fromBranches.map((b) => (
                <SelectItem key={b.name} value={`branch:${b.name}`}>
                  {t('solutions.deploy.branch', { name: b.name })}
                </SelectItem>
              ))}
              {fromVersions.map((v) => (
                <SelectItem key={v.version} value={`version:${v.version}`}>
                  {t('solutions.deploy.version', { version: v.version })}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
          {picked ? <PendingFrom key={other} source={picked} name={other.startsWith('version:') ? `v${other.slice(8)}` : other.slice(7)} /> : null}
        </section>
      ) : null}
    </div>
  );
}

