import { Download, PackageOpen, Trash2, Upload } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import {
  Badge,
  Button,
  Callout,
  Checkbox,
  Dialog,
  DialogBody,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  Input,
  Label,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  toastApiError,
  useConfirm,
} from '@dcms/ui';
import { followJob } from '../jobs/wait';
import {
  downloadVersion,
  type Environment,
  type ImportPlan,
  type PackageSource,
  type Solution,
  uninstallPlan,
  useCatalog,
  usePackageMutations,
  usePublisherMutations,
  usePublishers,
} from './api';

/** ADR 0045 S4: a solution's package, at a version, as this environment holds it; and taking it out of here. */
export function PackageActions({ solution, here }: { solution: Solution; here: Environment }) {
  const { t } = useTranslation();
  const m = usePackageMutations();
  const confirm = useConfirm();
  const [version, setVersion] = useState('');
  const fail = (err: unknown) => toastApiError(err, t);

  const uninstall = async () => {
    const plan = await uninstallPlan(solution.id, here.id).catch((err: unknown) => (fail(err), null));
    if (!plan) return;
    if (plan.blockers.length > 0) {
      toast.error(t('deployments.packages.uninstallBlocked', { what: plan.blockers.map((b) => b.detail).join(', ') }));
      return;
    }
    const ok = await confirm({
      title: t('deployments.packages.uninstallTitle', { name: solution.displayName, environment: here.name }),
      description: t('deployments.packages.uninstallBody', { count: plan.removed.length, items: plan.removed.map((r) => r.label ?? r.key).join(', ') }),
      confirmLabel: t('deployments.packages.uninstall'),
      destructive: true,
    });
    if (ok) {
      m.uninstall.mutate(
        { solution: solution.id, environment: here.id },
        { onSuccess: ({ jobId }) => void followJob(t, jobId, { loading: t('jobs.kinds.solutionsUninstall.title'), success: t('jobs.status.Succeeded') }).catch(() => undefined), onError: fail },
      );
    }
  };

  return (
    <form
      className="flex flex-wrap items-end gap-2"
      onSubmit={(e) => {
        e.preventDefault();
        const wanted = version.trim();
        m.makeVersion.mutate(
          { solution: solution.id, version: wanted },
          {
            onSuccess: ({ jobId }) =>
              void followJob(t, jobId, { loading: t('jobs.kinds.solutionsVersion.title'), success: t('jobs.status.Succeeded') })
                .then((job) => downloadVersion(solution, (job.result as { version: string }).version))
                .catch(() => undefined),
            onError: fail,
          },
        );
      }}
    >
      <div className="flex flex-col gap-1">
        <Label htmlFor={`version-${solution.id}`}>{t('deployments.packages.version')}</Label>
        <Input id={`version-${solution.id}`} className="w-32" placeholder="1.0" value={version} maxLength={40}
          onChange={(e) => setVersion(e.target.value)} />
      </div>
      <Button type="submit" size="sm" variant="outline" disabled={!/^\d+(\.\d+){1,3}$/.test(version.trim()) || m.makeVersion.isPending}>
        <Download className="h-4 w-4" /> {t('deployments.packages.export')}
      </Button>
      <span className="flex-1" />
      <Button type="button" size="sm" variant="ghost" disabled={m.uninstall.isPending} onClick={() => void uninstall()}>
        <Trash2 className="h-4 w-4" /> {t('deployments.packages.uninstall')}
      </Button>
    </form>
  );
}

/**
 * Importing a package: pick the file and the environment, review what it would do there, give it
 * the values it needs, and deploy it. When something stops it, an environment of its own is the
 * way: make one on the Environments page, empty, and pick it here.
 */
export function ImportPackage({ here, all }: { here: Environment; all: Environment[] }) {
  const { t } = useTranslation();
  const m = usePackageMutations();
  const [file, setFile] = useState<File | null>(null);
  // The package reviewed: an upload, or a catalogue version (S6).
  const [source, setSource] = useState<PackageSource | null>(null);
  const catalog = useCatalog();
  const [target, setTarget] = useState(here.id);
  const [plan, setPlan] = useState<ImportPlan | null>(null);
  const [managed, setManaged] = useState(true);
  const [confirmRemovals, setConfirmRemovals] = useState(false);
  const [values, setValues] = useState<Record<string, string>>({});
  const [links, setLinks] = useState<Record<string, string>>({});
  const fail = (err: unknown) => toastApiError(err, t);
  const envs = all.filter((e) => e.ready !== false);
  const others = envs.filter((e) => e.id !== target);

  const opened = (p: ImportPlan) => (setPlan(p), setValues({}), setLinks({}), setConfirmRemovals(false));
  const reviewSource = (s: PackageSource) => (setSource(s), m.plan.mutate({ source: s, environment: target }, { onSuccess: opened, onError: fail }));
  const review = (f: File) => m.upload.mutate(f, { onSuccess: ({ uploadId }) => reviewSource({ uploadId }), onError: fail });
  const reviewOffer = (name: string, version: string) => reviewSource({ catalogName: name, catalogVersion: version });
  const ready =
    plan !== null &&
    plan.blockers.length === 0 &&
    plan.variables.every((v) => (values[v.name] ?? '') !== '') &&
    plan.linkReferences.every((r) => links[r]) &&
    (plan.removed.length === 0 || confirmRemovals);

  return (
    <section className="flex flex-col gap-2">
      <Label htmlFor="package-file">{t('deployments.packages.importTitle')}</Label>
      <div className="flex flex-col gap-2 sm:flex-row">
        <Input id="package-file" type="file" accept=".zip" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />
        <Select value={target} onValueChange={setTarget}>
          <SelectTrigger className="sm:w-56" aria-label={t('deployments.packages.into')}>
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            {envs.map((e) => (
              <SelectItem key={e.id} value={e.id}>
                {e.name}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
        <Button disabled={!file || m.plan.isPending || m.upload.isPending} onClick={() => file && review(file)}>
          <Upload className="h-4 w-4" /> {t('deployments.packages.review')}
        </Button>
      </div>
      {(catalog.data ?? []).length > 0 ? (
        <ul className="flex flex-col gap-1 text-sm" aria-label={t('deployments.packages.catalog')}>
          {(catalog.data ?? []).map((o) => (
            <li key={o.latest.uniqueName} className="flex flex-wrap items-center gap-2">
              <span className="font-medium">{o.latest.displayName}</span>
              <span className="text-muted-foreground">{o.latest.version}</span>
              {o.installed !== null ? (
                <Badge tone={o.installed === o.latest.version ? 'secondary' : 'warning'}>
                  {o.installed === o.latest.version ? t('deployments.packages.upToDate') : t('deployments.packages.upgradeAvailable', { from: o.installed })}
                </Badge>
              ) : null}
              <span className="flex-1" />
              {o.installed !== o.latest.version ? (
                <Button size="sm" variant="outline" disabled={m.plan.isPending} onClick={() => reviewOffer(o.latest.uniqueName, o.latest.version)}>
                  {t('deployments.packages.review')}
                </Button>
              ) : null}
            </li>
          ))}
        </ul>
      ) : null}

      <Dialog open={plan !== null} onOpenChange={(open) => !open && setPlan(null)}>
        {plan ? (
          <DialogContent className="max-w-2xl">
            <DialogHeader>
              <DialogTitle>
                <PackageOpen className="mr-2 inline h-4 w-4" aria-hidden />
                {plan.manifest.displayName} {plan.manifest.version}
              </DialogTitle>
              <DialogDescription>
                {plan.installed
                  ? t('deployments.packages.upgrade', { from: plan.installed, environment: envs.find((e) => e.id === target)?.name })
                  : t('deployments.packages.install', { environment: envs.find((e) => e.id === target)?.name })}
              </DialogDescription>
            </DialogHeader>
            <DialogBody className="flex flex-col gap-4">
              {plan.blockers.length > 0 ? (
                <Callout tone="destructive" title={t('deployments.packages.blocked')}>
                  <ul className="list-disc pl-5">
                    {plan.blockers.map((b, i) => (
                      <li key={i}>{t(b.key, { detail: b.detail ?? '' })}</li>
                    ))}
                  </ul>
                  <p className="mt-2">{t('deployments.packages.newEnvironment')}</p>
                </Callout>
              ) : null}
              <ul className="flex flex-col gap-1 text-sm">
                {plan.items.map((i) => (
                  <li key={`${i.kind}/${i.key}`} className="flex items-center gap-2">
                    <Badge tone={i.action === 'blocked' ? 'destructive' : i.action === 'takeOver' ? 'warning' : 'secondary'}>
                      {t(`deployments.packages.actions.${i.action}`)}
                    </Badge>
                    <span className="text-muted-foreground">{i.kind}</span>
                    <span className="[overflow-wrap:anywhere]">{i.label ?? i.key}</span>
                  </li>
                ))}
              </ul>
              {plan.removed.length > 0 ? (
                <Callout tone="warning" title={t('deployments.packages.removed', { count: plan.removed.length })}>
                  <p className="[overflow-wrap:anywhere]">{plan.removed.map((r) => `${r.kind}: ${r.label ?? r.key}`).join(', ')}</p>
                  <label className="mt-2 flex items-center gap-2">
                    <Checkbox checked={confirmRemovals} onCheckedChange={(v) => setConfirmRemovals(v === true)} />
                    {t('deployments.packages.confirmRemovals')}
                  </label>
                </Callout>
              ) : null}
              {plan.variables.map((v) => (
                <div key={v.name} className="flex flex-col gap-1">
                  <Label htmlFor={`var-${v.name}`}>
                    {t(v.secret ? 'deployments.packages.secret' : 'deployments.packages.variable', { name: v.name })}
                  </Label>
                  <Input id={`var-${v.name}`} type={v.secret ? 'password' : 'text'} value={values[v.name] ?? ''}
                    onChange={(e) => setValues({ ...values, [v.name]: e.target.value })} />
                </div>
              ))}
              {plan.linkReferences.map((r) => (
                <div key={r} className="flex flex-col gap-1">
                  <Label>{t('deployments.packages.linkReference', { name: r })}</Label>
                  <Select value={links[r] ?? ''} onValueChange={(v) => setLinks({ ...links, [r]: v })}>
                    <SelectTrigger aria-label={t('deployments.packages.linkReference', { name: r })}>
                      <SelectValue placeholder={t('environments.linkReferences.target')} />
                    </SelectTrigger>
                    <SelectContent>
                      {others.map((e) => (
                        <SelectItem key={e.id} value={e.id}>
                          {e.name}
                        </SelectItem>
                      ))}
                    </SelectContent>
                  </Select>
                </div>
              ))}
              <label className="flex items-center gap-2 text-sm">
                <Checkbox checked={managed} onCheckedChange={(v) => setManaged(v === true)} />
                {t('deployments.packages.managed')}
              </label>
            </DialogBody>
            <DialogFooter>
              <Button variant="outline" onClick={() => setPlan(null)}>
                {t('common.cancel')}
              </Button>
              <Button
                disabled={!ready || !source || m.importPackage.isPending}
                onClick={() => {
                  if (!source) return;
                  const choices = { managed, variables: values, linkReferences: links, confirmRemovals };
                  m.importPackage.mutate(
                    { source, environment: target, choices },
                    {
                      onSuccess: ({ jobId }) => {
                        setPlan(null);
                        void followJob(t, jobId, { loading: t('jobs.kinds.solutionsImport.title'), success: t('jobs.status.Succeeded') }).catch(() => undefined);
                      },
                      onError: fail,
                    },
                  );
                }}
              >
                {t('deployments.packages.import')}
              </Button>
            </DialogFooter>
          </DialogContent>
        ) : null}
      </Dialog>
    </section>
  );
}

const NONE = '-';

/** ADR 0045 S5: the publisher of a solution, whose prefix what it adds from then on starts with. */
export function PublisherPicker({ solution }: { solution: Solution }) {
  const { t } = useTranslation();
  const publishers = usePublishers();
  const m = usePublisherMutations();
  return (
    <div className="flex flex-wrap items-center gap-2 text-sm">
      <span className="text-muted-foreground">{t('deployments.publishers.publisher')}</span>
      <Select
        value={solution.publisherId ?? NONE}
        onValueChange={(v) =>
          m.assign.mutate({ solution: solution.id, publisherId: v === NONE ? null : v }, { onError: (err) => toastApiError(err, t) })
        }
      >
        <SelectTrigger className="w-56" aria-label={t('deployments.publishers.publisher')}>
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
  );
}

export function CreatePublisher() {
  const { t } = useTranslation();
  const m = usePublisherMutations();
  const [name, setName] = useState('');
  const [prefix, setPrefix] = useState('');
  return (
    <form
      className="flex flex-col gap-2 sm:flex-row sm:items-end"
      onSubmit={(e) => {
        e.preventDefault();
        m.create.mutate(
          { uniqueName: name.trim(), prefix: prefix.trim() },
          { onSuccess: () => (setName(''), setPrefix('')), onError: (err) => toastApiError(err, t) },
        );
      }}
    >
      <div className="flex flex-1 flex-col gap-1">
        <Label htmlFor="publisher-name">{t('deployments.publishers.name')}</Label>
        <Input id="publisher-name" value={name} maxLength={63} placeholder="contoso" onChange={(e) => setName(e.target.value.toLowerCase())} />
      </div>
      <div className="flex flex-col gap-1">
        <Label htmlFor="publisher-prefix">{t('deployments.publishers.prefix')}</Label>
        <Input id="publisher-prefix" className="sm:w-32" value={prefix} maxLength={8} placeholder="cts"
          onChange={(e) => setPrefix(e.target.value.toLowerCase())} />
      </div>
      <Button type="submit" variant="outline" disabled={!name.trim() || !/^[a-z][a-z0-9]{1,7}$/.test(prefix.trim()) || m.create.isPending}>
        {t('deployments.publishers.create')}
      </Button>
    </form>
  );
}
