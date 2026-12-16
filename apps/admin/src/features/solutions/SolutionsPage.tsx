import { Link, useNavigate } from '@tanstack/react-router';
import { ArrowRight, Boxes, Library, Lock, Package, PackagePlus, Plus, Upload } from 'lucide-react';
import { useMemo, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Badge,
  Button,
  Card,
  CardContent,
  CenteredSpinner,
  Dialog,
  DialogBody,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  EmptyState,
  Input,
  Label,
  LoadFailed,
  Page,
  PageHeader,
  SectionHeader,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  Textarea,
  TourTarget,
  cn,
  toastApiError,
  usePageTour,
  usePermissions,
} from '@dcms/ui';
import { JobProgress } from '../../components/JobProgress';
import { can, Perm } from '../../lib/permissions';
import { getCurrentEnvironment } from '../../tenants';
import {
  type Environment,
  type PackageSource,
  type Solution,
  joinedBy,
  useCatalog,
  usePublishers,
  useSolutionItems,
  useSolutionMutations,
  useSolutions,
  useEnvironments,
} from '../environments/api';
import { ImportWizard } from './ImportWizard';
import { SolutionsGuide } from './SolutionsGuide';
import { compareVersions, inOrder, solutionPath } from './model';

/**
 * Solutions (ADR 0045): every set of configuration the workspace keeps, Main first, each with where
 * it is installed and at which version. The place to make one, import one, and open one to
 * commit, version and deploy it.
 */
export function SolutionsPage() {
  const { t } = useTranslation();
  const me = usePermissions();
  const environments = useEnvironments();
  const canManage = can(me, Perm.EnvironmentsManage);
  const solutions = useSolutions(!!environments.data?.enabled);
  const [creating, setCreating] = useState(false);
  const [exporting, setExporting] = useState(false);
  const [importing, setImporting] = useState<PackageSource | true | null>(null);
  const all = environments.data?.environments ?? [];
  const here = all.find((e) => e.name === (getCurrentEnvironment() ?? 'production'));
  // The page's tour, which the guide's last chapter starts: it points at the real controls.
  usePageTour(
    useMemo(
      () =>
        (['cards', 'new', 'import', 'catalogue'] as const).map((key) => ({
          target: `solutions.${key}`,
          title: t(`solutions.guide.tour.${key}.title`),
          body: t(`solutions.guide.tour.${key}.body`),
        })),
      [t],
    ),
  );

  if (environments.isLoading) return <CenteredSpinner />;
  if (environments.isError) return <LoadFailed onRetry={() => void environments.refetch()} />;

  return (
    <Page>
      <PageHeader
        title={t('solutions.title')}
        info={<SolutionsGuide />}
        description={t('solutions.description')}
        actions={
          canManage && here && !environments.data?.enabled ? (
            <Button variant="outline" onClick={() => setExporting(true)}>
              <PackagePlus className="h-4 w-4" /> {t('solutions.export.start')}
            </Button>
          ) : environments.data?.enabled && canManage ? (
            <div className="flex flex-wrap gap-2">
              <Button variant="outline" onClick={() => setExporting(true)}>
                <PackagePlus className="h-4 w-4" /> {t('solutions.export.start')}
              </Button>
              <TourTarget id="solutions.import">
                <Button variant="outline" onClick={() => setImporting(true)}>
                  <Upload className="h-4 w-4" /> {t('solutions.import')}
                </Button>
              </TourTarget>
              <TourTarget id="solutions.new">
                <Button onClick={() => setCreating(true)}>
                  <Plus className="h-4 w-4" /> {t('solutions.new')}
                </Button>
              </TourTarget>
            </div>
          ) : undefined
        }
      />
      {!environments.data?.enabled ? (
        <EmptyState icon={Boxes} title={t('deployments.off')} description={t('environments.offHint')} />
      ) : solutions.isError ? (
        <LoadFailed onRetry={() => void solutions.refetch()} />
      ) : !solutions.data ? (
        <CenteredSpinner />
      ) : (
        <TourTarget id="solutions.cards" className="grid grid-cols-1 gap-4 lg:grid-cols-2 2xl:grid-cols-3">
          {solutions.data.solutions.map((s) => (
            <SolutionCard key={s.id} solution={s} environments={inOrder(all)} here={here} preferred={joinedBy(solutions.data)?.id === s.id} />
          ))}
          {solutions.data.solutions.length === 1 && canManage ? (
            <Card className="border-dashed">
              <CardContent className="flex h-full flex-col items-start justify-center gap-3 pt-6">
                <PackagePlus className="h-6 w-6 text-muted-foreground" aria-hidden />
                <p className="text-sm text-muted-foreground">{t('solutions.firstHint')}</p>
                <Button variant="outline" size="sm" onClick={() => setCreating(true)}>
                  {t('solutions.new')}
                </Button>
              </CardContent>
            </Card>
          ) : null}
        </TourTarget>
      )}
      {creating ? <NewSolutionDialog onClose={() => setCreating(false)} /> : null}
      {exporting && here ? <NewSolutionDialog exportFrom={here} mainId={all.find((e) => e.isProduction)?.id ?? here.id} onClose={() => setExporting(false)} /> : null}
      {environments.data?.enabled && canManage ? <Catalogue onInstall={(source) => setImporting(source)} /> : null}
      {importing && here ? (
        <ImportWizard here={here} all={all} initial={importing === true ? undefined : importing} onClose={() => setImporting(null)} />
      ) : null}
    </Page>
  );
}

function SolutionCard({ solution, environments, here, preferred }: {
  solution: Solution;
  environments: Environment[];
  here: Environment | undefined;
  preferred: boolean;
}) {
  const { t } = useTranslation();
  const publishers = usePublishers(!!solution.publisherId);
  const publisher = publishers.data?.find((p) => p.id === solution.publisherId);
  return (
    <Card className="group relative transition-colors hover:border-primary/40">
      <CardContent className="flex h-full flex-col gap-3 pt-6">
        <div className="flex items-start gap-3">
          <span className="flex h-9 w-9 shrink-0 items-center justify-center rounded-md bg-muted" aria-hidden>
            {solution.isMain ? <Boxes className="h-4 w-4" /> : <Package className="h-4 w-4" />}
          </span>
          <div className="min-w-0 flex-1">
            <h2 className="truncate font-medium">
              <Link to={solutionPath(solution)} className="after:absolute after:inset-0 focus-visible:outline-none">
                {solution.displayName}
              </Link>
            </h2>
            <p className="truncate font-mono text-xs text-muted-foreground">{solution.isMain ? t('solutions.mainHint') : solution.uniqueName}</p>
          </div>
          <div className="flex shrink-0 flex-wrap justify-end gap-1">
            {publisher ? <Badge tone="outline">{publisher.prefix}-</Badge> : null}
            {preferred ? <Badge tone="secondary">{t('solutions.preferred')}</Badge> : null}
          </div>
        </div>
        {solution.description ? <p className="line-clamp-2 text-sm text-muted-foreground">{solution.description}</p> : null}
        <ol className="mt-auto flex flex-wrap items-center gap-1.5" aria-label={t('solutions.whereInstalled')}>
          {environments.map((e, i) => {
            const install = solution.isMain ? (e.headCommit ? { version: null, headCommit: e.headCommit, managed: false } : null) : solution.installs.find((x) => x.environmentId === e.id);
            return (
              <li key={e.id} className="flex items-center gap-1.5">
                {i === 0 ? null : environments[i - 1].laneId === e.laneId ? (
                  <ArrowRight className="h-3 w-3 text-muted-foreground" aria-hidden />
                ) : (
                  // Another lane: nothing deploys across.
                  <span aria-hidden className="mx-1 h-4 w-px bg-border" />
                )}
                <span
                  className={cn(
                    'inline-flex max-w-[11rem] items-center gap-1 rounded-md border px-2 py-0.5 text-xs',
                    install ? 'bg-background' : 'border-dashed text-muted-foreground',
                    e.id === here?.id && 'ring-1 ring-primary',
                  )}
                  title={install ? undefined : t('solutions.notInstalledIn', { name: e.name })}
                >
                  <span className="truncate">{e.name}</span>
                  {install ? (
                    <span className="font-mono text-muted-foreground">{install.version ?? install.headCommit?.slice(0, 7) ?? '—'}</span>
                  ) : null}
                  {install?.managed ? <Lock className="h-3 w-3" aria-label={t('solutions.managed')} /> : null}
                </span>
              </li>
            );
          })}
        </ol>
      </CardContent>
    </Card>
  );
}

const NONE = '-';

/** A new solution: its names and publisher; made by a job, then opened. */
/**
 * A new solution; with `exportFrom` (ADR 0048), filled with what that environment holds itself and
 * given its first version straight away, ready to download or install in another workspace.
 */
function NewSolutionDialog({ onClose, exportFrom, mainId }: { onClose: () => void; exportFrom?: Environment; mainId?: string }) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const m = useSolutionMutations();
  const publishers = usePublishers();
  const own = useSolutionItems(exportFrom ? (mainId ?? null) : null);
  // Everything it holds itself unless someone unticks some.
  const [left, setLeft] = useState<string[]>([]);
  const [version, setVersion] = useState('1.0.0');
  const items = (own.data ?? []).map((i) => `${i.kind}/${i.key}`);
  const chosen = items.filter((i) => !left.includes(i));
  const [name, setName] = useState('');
  const [display, setDisplay] = useState('');
  const [description, setDescription] = useState('');
  const [publisher, setPublisher] = useState(NONE);
  const [job, setJob] = useState<{ jobId: string; id: string } | null>(null);
  const valid =
    /^[a-z][a-z0-9-]{1,62}$/.test(name.trim()) &&
    !['main', 'configuration', 'default'].includes(name.trim()) &&
    (!exportFrom || (chosen.length > 0 && /^\d+\.\d+\.\d+$/.test(version.trim())));
  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>{exportFrom ? t('solutions.export.title', { environment: exportFrom.name }) : t('solutions.new')}</DialogTitle>
          <DialogDescription>{exportFrom ? t('solutions.export.hint') : t('solutions.newHint')}</DialogDescription>
        </DialogHeader>
        {job ? (
          <DialogBody>
            <JobProgress
              jobId={job.jobId}
              onDone={(done) => {
                if (done.status === 'Succeeded') void navigate({ to: `/solutions/${job.id}${exportFrom ? '?tab=versions' : ''}` as string });
              }}
            />
          </DialogBody>
        ) : (
          <form
            id="new-solution"
            className="flex flex-col gap-3"
            onSubmit={(e) => {
              e.preventDefault();
              if (exportFrom) {
                m.exportEnvironment.mutate(
                  {
                    uniqueName: name.trim(),
                    displayName: display.trim() || undefined,
                    publisherId: publisher === NONE ? null : publisher,
                    environment: exportFrom.id,
                    items: chosen.length === items.length ? undefined : chosen,
                    version: version.trim(),
                  },
                  { onSuccess: setJob, onError: (err) => toastApiError(err, t) },
                );
                return;
              }
              m.create.mutate(
                {
                  uniqueName: name.trim(),
                  displayName: display.trim() || undefined,
                  description: description.trim() || undefined,
                  publisherId: publisher === NONE ? null : publisher,
                },
                { onSuccess: setJob, onError: (err) => toastApiError(err, t) },
              );
            }}
          >
            <DialogBody className="flex flex-col gap-3">
              <div className="flex flex-col gap-1">
                <Label htmlFor="solution-display">{t('deployments.solutions.displayName')}</Label>
                <Input
                  id="solution-display"
                  value={display}
                  maxLength={200}
                  onChange={(e) => {
                    const next = e.target.value;
                    // The repository name follows the display name until someone edits it.
                    if (name === slug(display)) setName(slug(next));
                    setDisplay(next);
                  }}
                />
              </div>
              <div className="flex flex-col gap-1">
                <Label htmlFor="solution-name">{t('deployments.solutions.uniqueName')}</Label>
                <Input id="solution-name" className="font-mono" value={name} maxLength={63} placeholder="hr" onChange={(e) => setName(e.target.value.toLowerCase())} />
                {name && !valid ? <p className="text-xs text-destructive">{t('solutions.nameRule')}</p> : null}
              </div>
              <div className="flex flex-col gap-1">
                <Label htmlFor="solution-description">{t('solutions.descriptionLabel')}</Label>
                <Textarea id="solution-description" rows={2} value={description} maxLength={2000} onChange={(e) => setDescription(e.target.value)} />
              </div>
              <div className="flex flex-col gap-1">
                <Label htmlFor="solution-publisher">{t('deployments.publishers.publisher')}</Label>
                <Select value={publisher} onValueChange={setPublisher}>
                  <SelectTrigger id="solution-publisher">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value={NONE}>{t('deployments.publishers.none')}</SelectItem>
                    {(publishers.data ?? []).map((p) => (
                      <SelectItem key={p.id} value={p.id}>
                        {p.displayName} ({p.prefix}-)
                      </SelectItem>
                    ))}
                  </SelectContent>
                </Select>
              </div>
              {exportFrom ? (
                <>
                  <div className="flex flex-col gap-1">
                    <Label htmlFor="solution-version">{t('solutions.export.version')}</Label>
                    <Input id="solution-version" className="w-32 font-mono" value={version} onChange={(e) => setVersion(e.target.value)} />
                  </div>
                  <fieldset className="flex flex-col gap-1.5">
                    <legend className="mb-1 text-sm font-medium">{t('solutions.export.items', { count: chosen.length, total: items.length })}</legend>
                    {own.isLoading ? <CenteredSpinner /> : null}
                    {own.data && items.length === 0 ? <p className="text-sm text-muted-foreground">{t('solutions.export.nothing')}</p> : null}
                    <div className="max-h-56 overflow-y-auto rounded-md border p-2">
                      {(own.data ?? []).map((i) => {
                        const id = `${i.kind}/${i.key}`;
                        return (
                          <label key={id} className="flex items-center gap-2 py-0.5 text-sm">
                            <input
                              type="checkbox"
                              className="h-4 w-4"
                              checked={!left.includes(id)}
                              onChange={(e) => setLeft((was) => (e.target.checked ? was.filter((x) => x !== id) : [...was, id]))}
                            />
                            <Badge tone="outline">{t(`deployments.kinds.${i.kind}`, { defaultValue: i.kind })}</Badge>
                            <span className="min-w-0 [overflow-wrap:anywhere]">{i.label || i.key}</span>
                          </label>
                        );
                      })}
                    </div>
                  </fieldset>
                </>
              ) : null}
            </DialogBody>
          </form>
        )}
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>
            {t(job ? 'actions.close' : 'actions.cancel')}
          </Button>
          {job ? null : (
            <Button type="submit" form="new-solution" disabled={!valid || m.create.isPending || m.exportEnvironment.isPending}>
              {exportFrom ? t('solutions.export.submit') : t('solutions.create')}
            </Button>
          )}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

const slug = (text: string) =>
  text
    .normalize('NFKD')
    .replace(/[̀-ͯ]/g, '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .replace(/^[^a-z]+/, '')
    .slice(0, 63);

/** The platform's catalogue (ADR 0045 S6): each solution's newest version, and whether this workspace has it. */
function Catalogue({ onInstall }: { onInstall: (source: PackageSource) => void }) {
  const { t } = useTranslation();
  const catalog = useCatalog();
  if (!catalog.data || catalog.data.length === 0) return null;
  return (
    <TourTarget id="solutions.catalogue" className="mt-10 flex flex-col gap-3">
      <SectionHeader title={t('solutions.catalogue.title')} description={t('solutions.catalogue.hint')} />
      <div className="grid grid-cols-1 gap-3 lg:grid-cols-2 2xl:grid-cols-3">
        {catalog.data.map((c) => {
          const upgrade = !!c.installed && compareVersions(c.latest.version, c.installed) > 0;
          return (
            <Card key={c.latest.uniqueName}>
              <CardContent className="flex items-start gap-3 pt-6">
                <Library className="mt-0.5 h-5 w-5 shrink-0 text-muted-foreground" aria-hidden />
                <div className="min-w-0 flex-1">
                  <h3 className="truncate font-medium">{c.latest.displayName}</h3>
                  <p className="text-xs text-muted-foreground">
                    {[c.latest.publisher, `v${c.latest.version}`, c.installed ? t('solutions.catalogue.have', { version: c.installed }) : null].filter(Boolean).join(' · ')}
                  </p>
                  {c.latest.notes ? <p className="mt-1 line-clamp-3 whitespace-pre-wrap text-sm text-muted-foreground">{c.latest.notes}</p> : null}
                </div>
                {!c.installed || upgrade ? (
                  <Button size="sm" variant="outline" onClick={() => onInstall({ catalogName: c.latest.uniqueName, catalogVersion: c.latest.version })}>
                    {upgrade ? t('solutions.catalogue.upgrade', { version: c.latest.version }) : t('solutions.catalogue.install')}
                  </Button>
                ) : (
                  <Badge tone="secondary">{t('solutions.catalogue.upToDate')}</Badge>
                )}
              </CardContent>
            </Card>
          );
        })}
      </div>
    </TourTarget>
  );
}
