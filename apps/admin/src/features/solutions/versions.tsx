import { Download, GitCompare, Tag } from 'lucide-react';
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
  SectionHeader,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  Textarea,
  toastApiError,
} from '@dcms/ui';
import { JobProgress } from '../../components/JobProgress';
import {
  downloadVersion,
  type Environment,
  type Solution,
  type SolutionVersion,
  usePackageMutations,
  useSolutionVersions,
  useVersionDiff,
} from '../environments/api';
import { compareVersions, nextVersions, parseVersion } from './model';
import { ChangeRow, PendingFrom } from './review';

/**
 * A solution's versions (ADR 0045 part 2): each a tag and the package made from it, kept. Made
 * from what one environment holds, downloaded, and deployed into the environment on the page.
 */
export function VersionsTab({ solution, here, all, canManage, canDeploy }: {
  solution: Solution;
  here: Environment | undefined;
  all: Environment[];
  canManage: boolean;
  canDeploy: boolean;
}) {
  const { t, i18n } = useTranslation();
  const versions = useSolutionVersions(solution.id);
  const [making, setMaking] = useState(false);
  const [deploying, setDeploying] = useState<string | null>(null);
  const [compare, setCompare] = useState<[string, string] | null>(null);
  const list = useMemo(() => [...(versions.data ?? [])].sort((a, b) => compareVersions(b.version, a.version)), [versions.data]);
  const installedHere = solution.installs.find((i) => i.environmentId === here?.id);
  const name = (id: string) => all.find((e) => e.id === id)?.name ?? id.slice(0, 8);

  if (versions.isLoading) return <CenteredSpinner />;
  if (versions.isError) return <LoadFailed onRetry={() => void versions.refetch()} />;

  return (
    <div className="flex flex-col gap-4">
      <SectionHeader
        title={t('solutions.versions.title')}
        description={t('solutions.versions.hint')}
        actions={
          canManage && solution.installs.length > 0 ? (
            <Button onClick={() => setMaking(true)}>
              <Tag className="h-4 w-4" /> {t('solutions.versions.create')}
            </Button>
          ) : undefined
        }
      />
      {list.length === 0 ? (
        <EmptyState icon={Tag} title={t('solutions.versions.none')} description={t('solutions.versions.noneHint')} />
      ) : (
        <ol className="flex flex-col gap-3">
          {list.map((v, i) => (
            <li key={v.version}>
              <Card>
                <CardContent className="flex flex-col gap-2 pt-6">
                  <div className="flex flex-wrap items-center gap-2">
                    <h3 className="font-mono text-base font-semibold">v{v.version}</h3>
                    {i === 0 ? <Badge>{t('solutions.versions.latest')}</Badge> : null}
                    <Badge tone="outline">{t(`solutions.versions.sources.${v.source}`)}</Badge>
                    {v.installedIn.map((id) => (
                      <Badge key={id} tone={id === here?.id ? 'secondary' : 'outline'}>
                        {name(id)}
                      </Badge>
                    ))}
                    <span className="flex-1" />
                    <span className="font-mono text-xs text-muted-foreground" title={v.commit}>
                      {v.commit.slice(0, 8)}
                    </span>
                  </div>
                  <p className="text-xs text-muted-foreground">
                    {[
                      new Date(v.createdAt).toLocaleString(i18n.language),
                      v.createdBy,
                      v.madeIn ? t('solutions.versions.madeIn', { name: name(v.madeIn) }) : null,
                      v.size != null ? `${(v.size / 1024).toFixed(0)} KB` : null,
                    ]
                      .filter(Boolean)
                      .join(' · ')}
                  </p>
                  {v.notes ? <p className="whitespace-pre-wrap text-sm">{v.notes}</p> : null}
                  <div className="flex flex-wrap gap-2">
                    {v.package && canManage ? (
                      <Button size="sm" variant="outline" onClick={() => void downloadVersion(solution, v.version).catch((err: unknown) => toastApiError(err, t))}>
                        <Download className="h-4 w-4" /> {t('solutions.versions.download')}
                      </Button>
                    ) : null}
                    {canDeploy && installedHere && here && !v.installedIn.includes(here.id) ? (
                      <Button size="sm" variant="outline" onClick={() => setDeploying(deploying === v.version ? null : v.version)}>
                        {t('solutions.versions.deployHere', { name: here.name })}
                      </Button>
                    ) : null}
                    {list[i + 1] ? (
                      <Button size="sm" variant="ghost" onClick={() => setCompare([list[i + 1].version, v.version])}>
                        <GitCompare className="h-4 w-4" /> {t('solutions.versions.compare', { from: list[i + 1].version })}
                      </Button>
                    ) : null}
                  </div>
                  {deploying === v.version && here ? (
                    <div className="mt-2 border-t pt-4">
                      <PendingFrom source={{ version: v.version }} name={`v${v.version}`} />
                    </div>
                  ) : null}
                </CardContent>
              </Card>
            </li>
          ))}
        </ol>
      )}
      {making ? <CreateVersionDialog solution={solution} latest={list[0] ?? null} all={all} here={here} onClose={() => setMaking(false)} /> : null}
      {compare ? <CompareDialog solution={solution} from={compare[0]} to={compare[1]} onClose={() => setCompare(null)} /> : null}
    </div>
  );
}

/** A new version: which number, from which environment's head, and what changed. A job. */
function CreateVersionDialog({ solution, latest, all, here, onClose }: {
  solution: Solution;
  latest: SolutionVersion | null;
  all: Environment[];
  here: Environment | undefined;
  onClose: () => void;
}) {
  const { t } = useTranslation();
  const m = usePackageMutations();
  const next = nextVersions(latest?.version ?? null);
  const [version, setVersion] = useState(next.minor);
  const [notes, setNotes] = useState('');
  const sources = all.filter((e) => solution.installs.some((i) => i.environmentId === e.id && i.headCommit));
  const [from, setFrom] = useState((sources.find((e) => e.id === here?.id) ?? sources[0])?.id ?? '');
  const [jobId, setJobId] = useState<string | null>(null);
  const valid = !!parseVersion(version) && (!latest || compareVersions(version, latest.version) > 0);
  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>{t('solutions.versions.createTitle', { name: solution.displayName })}</DialogTitle>
          <DialogDescription>{t('solutions.versions.createHint')}</DialogDescription>
        </DialogHeader>
        {jobId ? (
          <DialogBody>
            <JobProgress jobId={jobId} />
          </DialogBody>
        ) : (
          <form
            id="create-version"
            onSubmit={(e) => {
              e.preventDefault();
              m.makeVersion.mutate(
                { solution: solution.id, version: version.trim(), notes: notes.trim() || undefined, environment: from || undefined },
                { onSuccess: (r) => setJobId(r.jobId), onError: (err) => toastApiError(err, t) },
              );
            }}
          >
            <DialogBody className="flex flex-col gap-3">
              <fieldset className="flex flex-col gap-2">
                <legend className="mb-1 text-sm font-medium">{t('solutions.versions.number')}</legend>
                <div className="flex flex-wrap gap-2">
                  {(['major', 'minor', 'patch'] as const).map((k) => (
                    <Button key={k} type="button" size="sm" variant={version === next[k] ? 'default' : 'outline'} onClick={() => setVersion(next[k])}>
                      {t(`solutions.versions.bump.${k}`)} <span className="font-mono">{next[k]}</span>
                    </Button>
                  ))}
                </div>
                <Input aria-label={t('solutions.versions.number')} className="w-40 font-mono" value={version} maxLength={40} onChange={(e) => setVersion(e.target.value)} />
                {version && !valid ? (
                  <p className="text-xs text-destructive">
                    {latest ? t('solutions.versions.mustBeHigher', { latest: latest.version }) : t('solutions.versions.badNumber')}
                  </p>
                ) : null}
              </fieldset>
              <div className="flex flex-col gap-1">
                <Label htmlFor="version-from">{t('solutions.versions.from')}</Label>
                <Select value={from} onValueChange={setFrom}>
                  <SelectTrigger id="version-from">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    {sources.map((e) => (
                      <SelectItem key={e.id} value={e.id}>
                        {e.name}
                      </SelectItem>
                    ))}
                  </SelectContent>
                </Select>
              </div>
              <div className="flex flex-col gap-1">
                <Label htmlFor="version-notes">{t('solutions.versions.notes')}</Label>
                <Textarea id="version-notes" rows={4} value={notes} maxLength={4000} onChange={(e) => setNotes(e.target.value)} />
              </div>
            </DialogBody>
          </form>
        )}
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>
            {t(jobId ? 'actions.close' : 'actions.cancel')}
          </Button>
          {jobId ? null : (
            <Button type="submit" form="create-version" disabled={!valid || !from || m.makeVersion.isPending}>
              {t('solutions.versions.create')}
            </Button>
          )}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

/** What changed between two versions, item by item. */
function CompareDialog({ solution, from, to, onClose }: { solution: Solution; from: string; to: string; onClose: () => void }) {
  const { t } = useTranslation();
  const diff = useVersionDiff(solution.id, from, to);
  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="max-h-[85vh] overflow-y-auto sm:max-w-3xl">
        <DialogHeader>
          <DialogTitle>{t('solutions.versions.compareTitle', { from, to })}</DialogTitle>
        </DialogHeader>
        {diff.isLoading ? <CenteredSpinner /> : null}
        {diff.isError ? <LoadFailed onRetry={() => void diff.refetch()} /> : null}
        {diff.data && diff.data.length === 0 ? <p className="text-sm text-muted-foreground">{t('solutions.versions.same')}</p> : null}
        <div className="flex flex-col gap-2">
          {(diff.data ?? []).map((c) => (
            <ChangeRow key={c.id} change={c} />
          ))}
        </div>
      </DialogContent>
    </Dialog>
  );
}

