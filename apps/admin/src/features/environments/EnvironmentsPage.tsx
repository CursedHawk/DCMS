import { ArrowDown, ArrowRight, ArrowUp, Check, ChevronRight, Circle, Layers, Link2, Loader2, Lock, LockOpen, Pencil, Plus, Route, Trash2 } from 'lucide-react';
import { useQueryClient } from '@tanstack/react-query';
import { useEffect, useRef, useState } from 'react';
import { toast } from 'sonner';
import { useTranslation } from 'react-i18next';
import { Navigate, useLocation, useNavigate, useSearch } from '@tanstack/react-router';
import {
  Badge,
  Button,
  Callout,
  Card,
  CardContent,
  CenteredSpinner,
  Checkbox,
  Dialog,
  DialogBody,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  EmptyState,
  SortableList,
  arrayMove,
  LANE_COLORS,
  LaneStationMark,
  laneStyle,
  laneVars,
  Input,
  Label,
  LoadFailed,
  Page,
  PageHeader,
  Progress,
  SectionHeader,
  Switch,
  Tabs,
  TabsContent,
  TabsList,
  TabsTrigger,
  cn,
  toastApiError,
  useConfirm,
} from '@dcms/ui';
import { Breadcrumbs } from '../../app/Breadcrumbs';
import { useJobs } from '../jobs/api';
import { useTabParam } from '../../lib/useTabParam';
import { LinksPanel } from './LinksPanel';
import { LocksPanel } from './LocksPanel';
import { GitPanel } from './GitPanel';
import { VariablesPanel } from './VariablesPanel';
import { ENVIRONMENT_NAME, NewEnvironmentDialog, type Purpose } from './NewEnvironmentDialog';
import {
  lockState,
  useDeleteEnvironment,
  useEnvironments,
  useEnableEnvironments,
  laneRepoName,
  useLaneMutations,
  useLinks,
  useOrderLanes,
  usePolicies,
  useUpdateEnvironment,
  type Environment,
  type Environments,
  type Lane,
  type SetupStep,
} from './api';
import { lanesOf } from './lanes';
import { useMoveStage } from './useMoveStage';

// Typed as plain strings: the router's route union is built from routes.tsx, which imports this page.
const SOLUTIONS: string = '/solutions';
/** ADR 0048: a section of Settings until the workspace has stages, then a Workspace page of its own. */
const SELF: string = '/environments';
const OFF: string = '/settings/environments';
const TABS = ['overview', 'locks', 'variables', 'links', 'git'] as const;

const COPY = 'environments.copy';

/**
 * Copies that failed in the last day. A failed copy removes its environment again, so the reason is
 * kept in its job and said here -- nowhere else would it show.
 */
function useFailedCopies() {
  const jobs = useJobs('failed', 20);
  const since = Date.now() - 24 * 3600 * 1000;
  return (jobs.data?.items ?? []).filter((j) => j.kind === COPY && Date.parse(j.createdAt) > since);
}

/** Says so when an environment being set up opens. */
function useReadyToasts(list: Environment[]) {
  const { t } = useTranslation();
  const qc = useQueryClient();
  const waiting = useRef(new Set<string>());
  useEffect(() => {
    for (const e of list) {
      if (e.ready === false) waiting.current.add(e.id);
      else if (waiting.current.delete(e.id)) {
        toast.success(t('environments.readyToast', { name: e.name }));
        void qc.invalidateQueries({ queryKey: ['me-tenants'] });
      }
    }
  }, [list, t, qc]);
}

/** Steps finished of all of them, for a bar. */
function setupProgress(steps: SetupStep[] | null | undefined) {
  const all = steps ?? [];
  return { done: all.filter((x) => x.state === 'done').length, count: all.length };
}

/**
 * Settings → Environments (ADR 0028): the workspace's pipeline at a glance, and each environment on
 * a page of its own (`?env=`) -- what it is, who may change what in it, and what it uses from the
 * others. Creating one is a dialog of three decisions rather than a form under the list.
 */
export function EnvironmentsPage() {
  const { t } = useTranslation();
  const environments = useEnvironments();
  const navigate = useNavigate();
  const search = useSearch({ strict: false }) as { env?: string };
  // The new-environment dialog, with what is decided already (a lane's "Add stage", a station's "Add temporary").
  const [creating, setCreating] = useState<false | { purpose?: Purpose; lane?: string; from?: string }>(false);
  const [editingLane, setEditingLane] = useState<Lane | null | undefined>(undefined);
  const [enabling, setEnabling] = useState(false);
  const [dismissed, setDismissed] = useState<string[]>([]);
  const list = environments.data?.environments ?? [];
  useReadyToasts(list);
  // A copy that failed removed its environment again: what stopped it is said here.
  const failed = useFailedCopies().filter((j) => !list.some((e) => e.name === j.params?.environment) && !dismissed.includes(j.id));
  const open = (name: string | undefined) => void navigate({ to: SELF, search: (name ? { env: name } : {}) as never });
  const selected = search.env ? list.find((e) => e.name === search.env) : undefined;
  const inSettings = useLocation().pathname.startsWith(OFF);

  // Old links (notifications, jobs) keep working whichever place the page has now.
  if (environments.data?.enabled && inSettings) return <Navigate to={SELF} search={search as never} replace />;
  if (environments.data && !environments.data.enabled && !inSettings) return <Navigate to={OFF} replace />;

  const dialog = (
    <>
      {creating && environments.data ? (
        <NewEnvironmentDialog
          data={environments.data}
          initial={creating}
          onClose={() => setCreating(false)}
          onCreated={(env) => {
            setCreating(false);
            open(env.name);
          }}
        />
      ) : null}
      {enabling ? (
        <EnableDialog
          onClose={() => setEnabling(false)}
          onEnabled={() => {
            setEnabling(false);
            // The line is named: its first stage next, as any stage is made.
            setCreating({ purpose: 'stage' });
          }}
        />
      ) : null}
      {editingLane !== undefined ? (
        <LaneDialog
          lane={editingLane}
          onClose={() => setEditingLane(undefined)}
          onCreated={(lane) => {
            setEditingLane(undefined);
            // A new lane gets its first stage straight away.
            setCreating({ purpose: 'stage', lane: lane.id });
          }}
        />
      ) : null}
    </>
  );

  if (selected) {
    return (
      <>
        <EnvironmentDetail env={selected} all={list} onDeleted={() => open(undefined)} />
        {dialog}
      </>
    );
  }

  return (
    <Page>
      <PageHeader
        title={t('environments.title')}
        description={t('environments.description')}
        actions={
          <>
            {environments.data?.enabled ? (
              <Button variant="outline" onClick={() => void navigate({ to: SOLUTIONS })}>
                {t('solutions.title')}
              </Button>
            ) : null}
            {environments.data?.enabled ? (
              <Button variant="outline" onClick={() => setEditingLane(null)}>
                <Route className="h-4 w-4" /> {t('lanes.newTitle')}
              </Button>
            ) : null}
            <Button onClick={() => (environments.data?.enabled ? setCreating({}) : setEnabling(true))} disabled={!environments.data}>
              <Plus className="h-4 w-4" /> {t('environments.new.title')}
            </Button>
          </>
        }
      />
      {environments.isLoading ? <CenteredSpinner /> : null}
      {environments.isError ? <LoadFailed onRetry={() => void environments.refetch()} /> : null}
      {failed.map((j) => (
        <div key={j.id} className="mb-4">
          <Callout tone="destructive" title={t('environments.copyFailed', { name: String(j.params?.environment ?? '') })}>
            <p>{t(j.errorKey ?? 'jobs.error.failed')}</p>
            {j.errorDetail ? <p className="mt-1 font-mono text-xs [overflow-wrap:anywhere]">{j.errorDetail}</p> : null}
            <Button variant="outline" size="sm" className="mt-2" onClick={() => setDismissed((d) => [...d, j.id])}>
              {t('environments.dismiss')}
            </Button>
          </Callout>
        </div>
      ))}
      {environments.data && !environments.data.enabled ? (
        <EmptyState
          icon={Layers}
          title={t('environments.emptyTitle')}
          description={t('environments.offHint')}
          action={
            <Button onClick={() => setEnabling(true)}>
              <Plus className="h-4 w-4" /> {t('environments.enable.start')}
            </Button>
          }
        />
      ) : null}
      {environments.data?.enabled ? (
        <LanesBoard
          data={environments.data}
          onOpen={open}
          onAddStage={(lane) => setCreating({ purpose: 'stage', lane })}
          onAddTemporary={(from) => setCreating({ purpose: 'feature', from })}
          onEditLane={setEditingLane}
        />
      ) : null}
      {dialog}
    </Page>
  );
}

/**
 * The lanes board (ADR 0046): each lane a line of stages left to right, as configuration travels it,
 * ending in its live stage; each stage's temporary environments beneath it. The main lane first.
 */
function LanesBoard({
  data,
  onOpen,
  onAddStage,
  onAddTemporary,
  onEditLane,
}: {
  data: Environments;
  onOpen: (name: string) => void;
  onAddStage: (lane: string) => void;
  onAddTemporary: (from: string) => void;
  onEditLane: (lane: Lane) => void;
}) {
  const { t } = useTranslation();
  const all = data.environments;
  const lanes = lanesOf(data);
  const orderLanes = useOrderLanes();
  const moveStage = useMoveStage();
  const moveLane = (from: number, to: number) =>
    orderLanes.mutate(arrayMove(lanes, from, to).filter((l) => !l.lane.isMain).map((l) => l.lane.id));
  return (
    <div className="flex flex-col gap-6">
      <p className="text-sm text-muted-foreground">{t('lanes.boardHint')}</p>
      <SortableList
        items={lanes}
        getId={(l) => l.lane.id}
        getLabel={(l) => t('lanes.lane', { name: l.lane.name })}
        onMove={moveLane}
        // The main lane is first, and one service lane has nowhere to go.
        disabled={(l) => l.lane.isMain || lanes.length < 3}
        className="flex flex-col gap-6"
      >
        {({ lane, stages, temporary }, laneHandle, at) => (
        <section
          aria-label={t('lanes.lane', { name: lane.name })}
          style={laneStyle(lane.color)}
          className={cn(laneVars, 'flex flex-col gap-3 border-l-4 border-l-[color:var(--lane)] pl-4')}
        >
          <div className="flex flex-wrap items-center gap-2">
            <h2 className="text-base font-semibold">{t('lanes.lane', { name: lane.name })}</h2>
            <span className="text-sm text-muted-foreground">{t('lanes.stages', { count: stages.length })}</span>
            <span className="ml-auto flex flex-wrap items-center gap-2">
              {laneHandle}
              {!lane.isMain && lanes.length > 2 ? (
                <>
                  <Button variant="ghost" size="icon" className="h-8 w-8" aria-label={t('lanes.up', { name: lane.name })} disabled={at <= 1} onClick={() => moveLane(at, at - 1)}>
                    <ArrowUp className="h-4 w-4" />
                  </Button>
                  <Button variant="ghost" size="icon" className="h-8 w-8" aria-label={t('lanes.down', { name: lane.name })} disabled={at >= lanes.length - 1} onClick={() => moveLane(at, at + 1)}>
                    <ArrowDown className="h-4 w-4" />
                  </Button>
                </>
              ) : null}
              <Button variant="outline" size="sm" onClick={() => onAddStage(lane.id)}>
                <Plus className="h-4 w-4" /> {t('lanes.addStage')}
              </Button>
              <Button variant="ghost" size="sm" onClick={() => onEditLane(lane)}>
                <Pencil className="h-4 w-4" /> {t('lanes.edit')}
              </Button>
            </span>
          </div>
          {stages.length === 0 ? <p className="text-sm text-muted-foreground">{t('lanes.noStages')}</p> : null}
          <SortableList
            as="ol"
            items={stages}
            getId={(s) => s.id}
            getLabel={(s) => s.name}
            onMove={(from, to) => {
              void moveStage(lane.id, stages, from, to);
              return false; // Asked first.
            }}
            // Production is the main lane's last stage.
            disabled={(s) => s.isProduction || stages.filter((x) => !x.isProduction).length < 2}
            aria-label={t('lanes.lane', { name: lane.name })}
            className="flex flex-col gap-2 lg:flex-row lg:items-start"
            itemClassName="flex flex-col gap-2 rounded-lg lg:flex-1 lg:flex-row lg:items-start"
          >
            {(stage, handle, i) => (
              <>
                <div className="flex min-w-0 flex-1 flex-col gap-2">
                  <div className="flex items-center gap-1">
                    {handle}
                    <div className="min-w-0 flex-1">
                      <EnvironmentTile env={stage} all={all} onOpen={onOpen} live={i === stages.length - 1} />
                    </div>
                  </div>
                  {(temporary.get(stage.id) ?? []).map((f) => (
                    <div key={f.id} className="flex items-stretch gap-2 pl-3">
                      <span aria-hidden className="mt-5 w-3 shrink-0 border-t-2 border-dashed border-[color:var(--lane)]" />
                      <div className="min-w-0 flex-1">
                        <EnvironmentTile env={f} all={all} onOpen={onOpen} />
                      </div>
                    </div>
                  ))}
                  {stage.ready !== false ? (
                    <button
                      type="button"
                      onClick={() => onAddTemporary(stage.id)}
                      className="self-start pl-3 text-xs text-muted-foreground underline-offset-4 hover:text-foreground hover:underline"
                    >
                      {t('lanes.addTemporary', { name: stage.name })}
                    </button>
                  ) : null}
                </div>
                {i < stages.length - 1 ? (
                  <span aria-hidden className="flex justify-center text-[color:var(--lane)] lg:mt-6">
                    <ArrowDown className="h-4 w-4 lg:hidden" />
                    <ArrowRight className="hidden h-4 w-4 lg:block" />
                  </span>
                ) : null}
              </>
            )}
          </SortableList>
        </section>
        )}
      </SortableList>
    </div>
  );
}

/** A lane's name and colour; a new service lane, or deleting an empty one. */
/**
 * ADR 0048: switching environments on. The workspace's configuration so far is one service line;
 * it is named here, and its git repository ("default" until now) takes the name. Its first stage
 * is the next dialog.
 */
function EnableDialog({ onClose, onEnabled }: { onClose: () => void; onEnabled: () => void }) {
  const { t } = useTranslation();
  const enable = useEnableEnvironments();
  const [name, setName] = useState('');
  const trimmed = name.trim();
  const save = () => enable.mutate(trimmed, { onSuccess: onEnabled, onError: (err) => toastApiError(err, t) });
  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{t('environments.enable.title')}</DialogTitle>
          <DialogDescription>{t('environments.enable.hint')}</DialogDescription>
        </DialogHeader>
        <DialogBody className="space-y-1.5">
          <Label htmlFor="line-name">{t('environments.enable.name')}</Label>
          <Input
            id="line-name"
            value={name}
            maxLength={64}
            placeholder={t('environments.enable.namePlaceholder')}
            onChange={(e) => setName(e.target.value)}
            onKeyDown={(e) => e.key === 'Enter' && trimmed && !enable.isPending && save()}
          />
          <p className="text-xs text-muted-foreground">
            {t('environments.enable.repository', { name: trimmed ? laneRepoName(trimmed) : '…' })}
          </p>
        </DialogBody>
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>
            {t('actions.cancel')}
          </Button>
          <Button disabled={!trimmed || enable.isPending} onClick={save}>
            {enable.isPending ? <Loader2 className="h-4 w-4 animate-spin" /> : null} {t('environments.enable.next')}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

function LaneDialog({ lane, onClose, onCreated }: { lane: Lane | null; onClose: () => void; onCreated: (lane: Lane) => void }) {
  const { t } = useTranslation();
  const m = useLaneMutations();
  const [name, setName] = useState(lane?.name ?? '');
  const [color, setColor] = useState<string | undefined>(lane?.color);
  const onError = (err: unknown) => toastApiError(err, t);
  const save = () =>
    lane
      ? m.update.mutate({ id: lane.id, name: name.trim(), color }, { onSuccess: onClose, onError })
      : m.create.mutate({ name: name.trim(), color }, { onSuccess: (created) => onCreated(created), onError });
  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{lane ? t('lanes.editTitle', { name: lane.name }) : t('lanes.newTitle')}</DialogTitle>
          <DialogDescription>{lane ? t('lanes.editHint') : t('lanes.newHint')}</DialogDescription>
        </DialogHeader>
        <DialogBody className="space-y-4">
          <div className="space-y-1.5">
            <Label htmlFor="lane-name">{t('lanes.name')}</Label>
            <Input id="lane-name" value={name} maxLength={64} placeholder={t('lanes.namePlaceholder')} onChange={(e) => setName(e.target.value)} />
            {/* ADR 0048: the repository follows the name, and git over SSH does not follow renames. */}
            {lane && name.trim() && name.trim() !== lane.name ? <p className="text-xs text-muted-foreground">{t('lanes.renameRepo')}</p> : null}
          </div>
          <fieldset className="space-y-1.5">
            <legend className="text-sm font-medium">{t('lanes.color')}</legend>
            <div className="flex flex-wrap gap-2">
              {Object.keys(LANE_COLORS).map((c) => (
                <button
                  key={c}
                  type="button"
                  aria-pressed={color === c}
                  aria-label={t(`lanes.colors.${c}`)}
                  onClick={() => setColor(c)}
                  style={laneStyle(c)}
                  className={cn(
                    laneVars,
                    'h-8 w-8 rounded-full border-2 border-background bg-[color:var(--lane)] ring-offset-background focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring',
                    color === c && 'ring-2 ring-[color:var(--lane)] ring-offset-2',
                  )}
                />
              ))}
            </div>
          </fieldset>
        </DialogBody>
        <DialogFooter>
          {lane && !lane.isMain ? (
            <Button variant="ghost" className="mr-auto text-destructive-text" onClick={() => m.remove.mutate(lane.id, { onSuccess: onClose, onError })}>
              <Trash2 className="h-4 w-4" /> {t('lanes.delete')}
            </Button>
          ) : null}
          <Button variant="outline" onClick={onClose}>
            {t('actions.cancel')}
          </Button>
          <Button disabled={!name.trim() || m.create.isPending || m.update.isPending} onClick={save}>
            {lane ? t('actions.save') : t('lanes.create')}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

/** One environment as the overview shows it: what it is, how locked, what it uses -- and the way in. */
function EnvironmentTile({ env, all, onOpen, live }: { env: Environment; all: Environment[]; onOpen: (name: string) => void; live?: boolean }) {
  const { t } = useTranslation();
  const policies = usePolicies(env.id);
  const links = useLinks(env.id);
  const lock = policies.data ? lockState(policies.data) : null;
  const sources = all.filter((e) => env.promotesFrom.includes(e.id)).map((e) => e.name);
  return (
    <button
      type="button"
      onClick={() => onOpen(env.name)}
      className={cn(
        'group flex h-full w-full items-start gap-3 rounded-lg border bg-card p-3 text-left',
        'focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring can-hover:hover:border-primary/50',
        live && 'border-[color:var(--lane)]/50',
      )}
    >
      <LaneStationMark className="mt-1" live={live} temporary={env.purpose === 'feature'} pending={env.ready === false} />
      <span className="min-w-0 flex-1 space-y-1.5">
        <span className="flex flex-wrap items-center gap-1.5">
          <span className="min-w-0 font-semibold [overflow-wrap:anywhere]">{env.name}</span>
          <PurposeBadge env={env} live={live} />
        </span>
        <span className="block text-xs text-muted-foreground">
          {env.purpose === 'feature'
              ? t('environments.tile.branchOf', { name: all.find((e) => e.id === env.forkedFrom)?.name ?? '?' })
              : sources.length > 0
              ? t('environments.tile.takesFrom', { names: sources.join(', ') })
              : t('environments.tile.takesNothing')}
        </span>
        <span className="flex flex-wrap gap-1.5">
          {env.ready === false ? (
            <Badge tone="warning">
              <Loader2 className="h-3 w-3 animate-spin motion-reduce:animate-none" aria-hidden />
              {t('environments.settingUpCount', setupProgress(env.setup))}
            </Badge>
          ) : null}
          {lock ? (
            <Badge tone={lock === 'locked' ? 'secondary' : 'outline'}>
              {lock === 'open' ? <LockOpen className="h-3 w-3" aria-hidden /> : <Lock className="h-3 w-3" aria-hidden />}
              {t(`environments.tile.lock.${lock}`)}
            </Badge>
          ) : null}
          {links.data && links.data.length > 0 ? (
            <Badge tone="outline">
              <Link2 className="h-3 w-3" aria-hidden /> {t('environments.tile.links', { count: links.data.length })}
            </Badge>
          ) : null}
        </span>
      </span>
      <ChevronRight className="mt-1 h-4 w-4 shrink-0 text-muted-foreground" aria-hidden />
    </button>
  );
}

function PurposeBadge({ env, live }: { env: Environment; live?: boolean }) {
  const { t } = useTranslation();
  if (env.isProduction) return <Badge tone="outline">{t('environments.root')}</Badge>;
  if (env.purpose === 'feature') return <Badge tone="outline">{t('lanes.temporary')}</Badge>;
  if (live) return <Badge tone="outline">{t('lanes.live')}</Badge>;
  return null;
}

/** One environment: its settings, its locks, its links -- each a tab, kept in the URL. */
function EnvironmentDetail({ env, all, onDeleted }: { env: Environment; all: Environment[]; onDeleted: () => void }) {
  const { t } = useTranslation();
  const [tab, setTab] = useTabParam('tab', TABS, 'overview');
  const deploysInto = all.filter((e) => e.promotesFrom.includes(env.id)).map((e) => e.name);
  const takesFrom = all.filter((e) => env.promotesFrom.includes(e.id)).map((e) => e.name);
  const summary = [
    takesFrom.length > 0 ? t('environments.tile.takesFrom', { names: takesFrom.join(', ') }) : null,
    deploysInto.length > 0 ? t('environments.detail.deploysInto', { names: deploysInto.join(', ') }) : null,
  ]
    .filter(Boolean)
    .join('. ');

  return (
    <Page>
      <PageHeader
        crumbs={<Breadcrumbs items={[{ label: t('environments.title'), to: SELF }, { label: env.name }]} />}
        title={
          <span className="flex flex-wrap items-center gap-2">
            {env.name}
            <PurposeBadge env={env} />
          </span>
        }
        description={summary || undefined}
      />
      {env.ready === false ? <SetupPanel env={env} /> : null}
      {env.ready !== false ? (
      <Tabs value={tab} onValueChange={setTab}>
        <TabsList>
          {TABS.filter((v) => v !== 'git' || env.headCommit).map((v) => (
            <TabsTrigger key={v} value={v}>
              {t(`environments.tabs.${v}`)}
            </TabsTrigger>
          ))}
        </TabsList>
        <TabsContent value="overview">
          <OverviewTab env={env} all={all} onDeleted={onDeleted} />
        </TabsContent>
        <TabsContent value="locks">
          <LocksPanel environmentId={env.id} />
        </TabsContent>
        <TabsContent value="git">
          {env.headCommit ? <GitPanel env={env} /> : null}
        </TabsContent>
        <TabsContent value="variables">
          <VariablesPanel environmentId={env.id} />
        </TabsContent>
        <TabsContent value="links">
          <LinksPanel env={env} all={all} />
        </TabsContent>
      </Tabs>
      ) : null}
    </Page>
  );
}

function OverviewTab({ env, all, onDeleted }: { env: Environment; all: Environment[]; onDeleted: () => void }) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const confirm = useConfirm();
  const update = useUpdateEnvironment();
  const remove = useDeleteEnvironment();
  const [name, setName] = useState(env.name);
  const onError = (err: unknown) => toastApiError(err, t);
  // Deployments stay within a lane (ADR 0046): its stages and their temporary environments.
  const stages = all.filter((e) => e.purpose !== 'feature' && e.laneId === env.laneId).sort((a, b) => a.order - b.order);
  const at = stages.findIndex((e) => e.id === env.id);
  const others = all.filter((e) => e.id !== env.id && (e.laneId === env.laneId || env.promotesFrom.includes(e.id)));
  // Production stays the main lane's last stage.
  const fixedLast = (other: Environment) => other.isProduction || env.isProduction;

  const moveStage = useMoveStage();
  const toggleSource = (source: string, on: boolean) =>
    update.mutate(
      { id: env.id, promotesFrom: on ? [...env.promotesFrom, source] : env.promotesFrom.filter((s) => s !== source) },
      { onError },
    );
  const destroy = async () => {
    const ok = await confirm({
      title: t('environments.deleteTitle', { name: env.name }),
      description: t('environments.deleteHint'),
      confirmLabel: t('actions.delete'),
      destructive: true,
    });
    if (ok) remove.mutate(env.id, { onSuccess: onDeleted, onError });
  };

  return (
    <div className="flex max-w-3xl flex-col gap-6">
      <section className="flex flex-col gap-3">
        <SectionHeader title={t('environments.detail.name')} />
        <form
          className="flex flex-col gap-2 sm:flex-row sm:items-end"
          onSubmit={(e) => {
            e.preventDefault();
            update.mutate(
              { id: env.id, name: name.trim() },
              { onSuccess: () => void navigate({ to: SELF, search: { env: name.trim() } as never, replace: true }), onError },
            );
          }}
        >
          <div className="flex-1 space-y-1.5">
            <Label htmlFor="env-name">{t('environments.name')}</Label>
            <Input id="env-name" value={name} onChange={(e) => setName(e.target.value.toLowerCase())} />
          </div>
          <Button type="submit" variant="outline" disabled={name.trim() === env.name || !ENVIRONMENT_NAME.test(name.trim()) || update.isPending}>
            {t('environments.rename')}
          </Button>
        </form>
      </section>

      <section className="flex flex-col gap-3">
          <SectionHeader title={t('environments.receivesFrom')} description={t('lanes.receivesHint')} />
          <Card>
            <CardContent className="grid grid-cols-1 gap-2 pt-6 sm:grid-cols-2">
              {others.map((other) => {
                const id = `from-${env.id}-${other.id}`;
                return (
                  <label key={other.id} htmlFor={id} className="flex items-center gap-2 text-sm">
                    <Checkbox id={id} checked={env.promotesFrom.includes(other.id)} onCheckedChange={(on) => toggleSource(other.id, on === true)} />
                    <span className="min-w-0 [overflow-wrap:anywhere]">{other.name}</span>
                  </label>
                );
              })}
            </CardContent>
          </Card>
          {env.purpose === 'stage' && stages.length > 1 ? (
            <div className="flex flex-wrap items-center gap-2">
              <span className="text-sm text-muted-foreground">{t('environments.detail.position', { at: at + 1, count: stages.length })}</span>
              <Button variant="outline" size="sm" disabled={at <= 0 || fixedLast(stages[at - 1])} onClick={() => void moveStage(env.laneId, stages, at, at - 1)}>
                <ArrowUp className="h-4 w-4" /> {t('environments.moveUp')}
              </Button>
              <Button variant="outline" size="sm" disabled={at < 0 || at >= stages.length - 1 || fixedLast(stages[at + 1])} onClick={() => void moveStage(env.laneId, stages, at, at + 1)}>
                <ArrowDown className="h-4 w-4" /> {t('environments.moveDown')}
              </Button>
            </div>
          ) : null}
        </section>

      {env.purpose === 'feature' ? (
        <section className="flex flex-col gap-3">
          <SectionHeader
            title={t('environments.detail.feature')}
            description={t('environments.featureOf', { name: all.find((e) => e.id === env.forkedFrom)?.name ?? '?' })}
          />
          <Card>
            <CardContent className="flex flex-col gap-3 pt-6">
              <label className="flex items-start gap-3">
                <Switch
                  className="mt-0.5"
                  checked={env.mergesOwnChangesOnly}
                  onCheckedChange={(on) => update.mutate({ id: env.id, mergesOwnChangesOnly: on }, { onError })}
                />
                <span className="text-sm">
                  <span className="block font-medium">{t('environments.detail.ownOnly')}</span>
                  <span className="block text-xs text-muted-foreground">{t('environments.detail.ownOnlyHint')}</span>
                </span>
              </label>
              <label className="flex items-start gap-3">
                <Switch
                  className="mt-0.5"
                  checked={env.deleteWhenMerged}
                  onCheckedChange={(on) => update.mutate({ id: env.id, deleteWhenMerged: on }, { onError })}
                />
                <span className="text-sm">
                  <span className="block font-medium">{t('environments.deleteWhenMerged')}</span>
                  <span className="block text-xs text-muted-foreground">{t('environments.new.deleteWhenMergedHint')}</span>
                </span>
              </label>
            </CardContent>
          </Card>
        </section>
      ) : null}

      {!env.isProduction ? (
        <section className="flex flex-col gap-3">
          <SectionHeader title={t('environments.detail.danger')} />
          <Card className="border-destructive/40">
            <CardContent className="flex flex-col gap-3 pt-6 sm:flex-row sm:items-center">
              <p className="min-w-0 flex-1 text-sm text-muted-foreground">{t('environments.deleteHint')}</p>
              <Button variant="destructive" onClick={() => void destroy()}>
                <Trash2 className="h-4 w-4" /> {t('environments.detail.delete', { name: env.name })}
              </Button>
            </CardContent>
          </Card>
        </section>
      ) : null}
    </div>
  );
}

/**
 * A new environment as it is being made: each step of the copy, what it is on now and how far it
 * got. It opens -- and this page turns into its settings -- once every step is done.
 */
function SetupPanel({ env }: { env: Environment }) {
  const { t } = useTranslation();
  const steps = env.setup ?? [];
  const { done, count } = setupProgress(steps);
  const label = (key: string) => {
    const [group, name] = [key.slice(0, key.indexOf(':')), key.slice(key.indexOf(':') + 1)];
    return group === 'kind'
      ? t(`deployments.kinds.${name}`, { defaultValue: name })
      : t(`environments.copyScopes.${name}`, { defaultValue: name });
  };
  const detail = (step: SetupStep) => {
    if (step.state === 'waiting') return t('environments.setup.waiting');
    if (step.key.startsWith('data:')) {
      return step.state === 'done' ? t('environments.setup.rows', { count: step.done }) : t('environments.setup.copying');
    }
    if (step.state === 'running') {
      return t('environments.setup.item', { item: step.item ?? '', at: step.done + 1, count: step.total ?? 0 });
    }
    return step.total ? t('environments.setup.copied', { count: step.total }) : t('environments.setup.none');
  };
  return (
    <Card>
      <CardContent className="flex flex-col gap-4 pt-6">
        <div className="space-y-2">
          <p className="font-medium">{t('environments.settingUpTitle')}</p>
          <p className="text-sm text-muted-foreground">{t('environments.settingUpHint')}</p>
          <Progress value={count > 0 ? (done / count) * 100 : 0} aria-label={t('environments.settingUpCount', { done, count })} />
          <p className="text-xs text-muted-foreground">{steps.length > 0 ? t('environments.settingUpCount', { done, count }) : t('environments.setup.queued')}</p>
        </div>
        {steps.length > 0 ? (
          <ol className="divide-y rounded-md border">
            {steps.map((step) => (
              <li key={step.key} className="flex items-center gap-3 px-3 py-2 text-sm">
                {step.state === 'done' ? (
                  <Check className="h-4 w-4 shrink-0 text-success-foreground" aria-hidden />
                ) : step.state === 'running' ? (
                  <Loader2 className="h-4 w-4 shrink-0 animate-spin text-primary motion-reduce:animate-none" aria-hidden />
                ) : (
                  <Circle className="h-4 w-4 shrink-0 text-muted-foreground/50" aria-hidden />
                )}
                <span className={cn('min-w-0 flex-1', step.state === 'waiting' && 'text-muted-foreground')}>{label(step.key)}</span>
                <span className="min-w-0 text-right text-xs text-muted-foreground [overflow-wrap:anywhere]">{detail(step)}</span>
              </li>
            ))}
          </ol>
        ) : null}
      </CardContent>
    </Card>
  );
}
