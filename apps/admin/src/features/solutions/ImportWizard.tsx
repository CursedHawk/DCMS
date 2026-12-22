import { Link } from '@tanstack/react-router';
import { AlertTriangle, Check, FilePlus2, Library, Lock, PackageOpen, Upload } from 'lucide-react';
import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Badge,
  Button,
  Callout,
  CenteredSpinner,
  Checkbox,
  Input,
  Label,
  LoadFailed,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  Sheet,
  SheetBody,
  SheetContent,
  SheetDescription,
  SheetFooter,
  SheetHeader,
  SheetTitle,
  Spinner,
  cn,
  toastApiError,
} from '@dcms/ui';
import { toast } from 'sonner';
import { JobProgress } from '../../components/JobProgress';
import { api } from '../../lib/api';
import { waitForJob } from '../jobs/wait';
import { formatSize } from '../media/api';
import {
  type Environment,
  type ImportPlan,
  type Decision,
  type PackageItem,
  type PackageSource,
  useAddEnvironment,
  useCatalog,
  usePackageMutations,
} from '../environments/api';
import { FieldDiff } from './review';

const STEPS = ['source', 'target', 'review', 'values', 'confirm'] as const;
type Step = (typeof STEPS)[number];

/** What a blocker the wizard can do something about leads to. */
const FIXABLE = new Set(['environments.errors.ownedByAnother', 'environments.errors.solutionRequired', 'environments.errors.importGated']);

/**
 * Importing a solution package (ADR 0045 part 2), step by step: the package (a file, or a version
 * from the catalogue), where it goes (an environment, or a new empty one), what it does there --
 * every clash shown, renamed where it can be, a required solution installed first from the
 * catalogue -- the values it needs, and a last look before the import job runs.
 */
export function ImportWizard({ here, all, onClose, initial }: {
  here: Environment;
  all: Environment[];
  onClose: () => void;
  /** A catalogue version to start from (the catalogue's Install). */
  initial?: PackageSource;
}) {
  const { t } = useTranslation();
  const m = usePackageMutations();
  const [step, setStep] = useState<Step>(initial ? 'target' : 'source');
  const [source, setSource] = useState<PackageSource | null>(initial ?? null);
  const [sourceName, setSourceName] = useState(initial?.catalogName ? `${initial.catalogName} ${initial.catalogVersion}` : '');
  const [target, setTarget] = useState(here.id);
  const [environments, setEnvironments] = useState(all);
  const [renames, setRenames] = useState<Record<string, string>>({});
  const [decisions, setDecisions] = useState<Record<string, string>>({});
  const [settings, setSettings] = useState<Record<string, Record<string, string>>>({});
  const [plan, setPlan] = useState<ImportPlan | null>(null);
  const [planning, setPlanning] = useState(false);
  const [values, setValues] = useState<Record<string, string>>({});
  const [links, setLinks] = useState<Record<string, string>>({});
  const [managed, setManaged] = useState(true);
  const [confirmRemovals, setConfirmRemovals] = useState(false);
  const [jobId, setJobId] = useState<string | null>(null);
  const [done, setDone] = useState<{ solutionId: string; name: string; version: string } | null>(null);
  const targetEnv = environments.find((e) => e.id === target);

  const replan = (wanted = renames, given = settings) => {
    if (!source) return;
    setPlanning(true);
    m.plan.mutate(
      {
        source,
        environment: target,
        choices:
          Object.keys(wanted).length || Object.keys(given).length
            ? { ...(Object.keys(wanted).length ? { renames: wanted } : {}), ...(Object.keys(given).length ? { settings: given } : {}) }
            : undefined,
      },
      {
        onSuccess: (p) => {
          setPlan(p);
          // Defaults the solution's makers gave, where nothing is typed yet.
          setValues((was) => ({ ...Object.fromEntries(p.variables.filter((v) => !v.secret && v.default).map((v) => [v.name, v.default!])), ...was }));
        },
        onError: (err) => toastApiError(err, t),
        onSettled: () => setPlanning(false),
      },
    );
  };

  // A new target, or a new package: the plan is read again, and what was decided over the last one is asked again.
  useEffect(() => {
    setPlan(null);
    setDecisions({});
    setConfirmRemovals(false);
    if (step !== 'source' && step !== 'target') replan();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [source, target]);

  const go = (next: Step) => {
    if (next === 'review' && !plan) replan();
    setStep(next);
  };

  const blockers = plan?.blockers ?? [];
  const unfixable = blockers.filter((b) => !FIXABLE.has(b.key));
  // ADR 0048: every item the plan asks about is answered before the import starts.
  const undecided = (plan?.items ?? []).filter(
    (i) =>
      (i.choices?.length && !i.choices.includes(decisions[`${i.kind}/${i.key}`] as never)) ||
      // A setting that does not fit needs a value, unless what is here is kept.
      (i.settings?.length && decisions[`${i.kind}/${i.key}`] !== 'keep'),
  );
  const valuesMissing =
    (plan?.variables ?? []).some((v) => !values[v.name]) || (plan?.linkReferences ?? []).some((r) => !links[r]);
  const canGo: Record<Step, boolean> = {
    source: !!source,
    target: !!targetEnv,
    review: !!plan && blockers.length === 0 && undecided.length === 0,
    values: !!plan && !valuesMissing,
    confirm: !!plan && blockers.length === 0 && undecided.length === 0 && !valuesMissing && (plan.removed.length === 0 || confirmRemovals),
  };
  const index = STEPS.indexOf(step);

  return (
    <Sheet open onOpenChange={(open) => !open && onClose()}>
      <SheetContent side="right" width="w-full sm:w-[44rem]">
        <SheetHeader>
          <SheetTitle>{t('solutions.import')}</SheetTitle>
          <SheetDescription>{t('solutions.importHint')}</SheetDescription>
        </SheetHeader>
        <SheetBody className="flex flex-col gap-5">
          {jobId ? null : (
            <ol className="flex flex-wrap gap-x-4 gap-y-1 text-xs" aria-label={t('solutions.wizard.steps')}>
              {STEPS.map((s, i) => (
                <li
                  key={s}
                  aria-current={s === step ? 'step' : undefined}
                  className={cn('flex items-center gap-1.5', s === step ? 'font-medium text-foreground' : 'text-muted-foreground')}
                >
                  <span
                    className={cn(
                      'flex h-5 w-5 items-center justify-center rounded-full border text-[10px]',
                      i < index && 'border-primary bg-primary text-primary-foreground',
                      s === step && 'border-primary',
                    )}
                    aria-hidden
                  >
                    {i < index ? <Check className="h-3 w-3" /> : i + 1}
                  </span>
                  {t(`solutions.wizard.${s}.title`)}
                </li>
              ))}
            </ol>
          )}

          {jobId ? (
            done ? (
              <Callout tone="success" title={t('solutions.wizard.doneTitle', { name: done.name, version: done.version })}>
                <Link to={`/solutions/${done.solutionId}` as string} className="underline underline-offset-4" onClick={onClose}>
                  {t('solutions.wizard.openSolution')}
                </Link>
              </Callout>
            ) : (
              <JobProgress
                jobId={jobId}
                onDone={(job) => {
                  const r = job.result as { solutionId?: string; name?: string; version?: string } | null;
                  if (job.status === 'Succeeded' && r?.solutionId) setDone({ solutionId: r.solutionId, name: r.name ?? '', version: r.version ?? '' });
                }}
              />
            )
          ) : step === 'source' ? (
            <SourceStep
              onPick={(s, name) => {
                setSource(s);
                setSourceName(name);
                setRenames({});
                setSettings({});
                setValues({});
                setLinks({});
              }}
              picked={sourceName}
            />
          ) : step === 'target' ? (
            <TargetStep
              environments={environments}
              target={target}
              onPick={setTarget}
              onCreated={(e) => {
                setEnvironments((was) => [...was, e]);
                setTarget(e.id);
              }}
            />
          ) : !plan && m.plan.isError && !planning ? (
            <LoadFailed onRetry={() => replan()} />
          ) : !plan || planning ? (
            <CenteredSpinner />
          ) : step === 'review' ? (
            <ReviewStep
              plan={plan}
              target={targetEnv!}
              renames={renames}
              decisions={decisions}
              onDecide={(id, d) => setDecisions((was) => ({ ...was, [id]: d }))}
              unfixable={unfixable}
              onRename={(next) => {
                setRenames(next);
                replan(next);
              }}
              settings={settings}
              onSettings={(next) => {
                setSettings(next);
                replan(renames, next);
              }}
              onNewEnvironment={() => setStep('target')}
              onInstalled={() => replan()}
              targetId={target}
            />
          ) : step === 'values' ? (
            <ValuesStep plan={plan} environments={environments.filter((e) => e.id !== target)} values={values} links={links} onValues={setValues} onLinks={setLinks} />
          ) : (
            <ConfirmStep
              plan={plan}
              target={targetEnv!}
              managed={managed}
              onManaged={setManaged}
              confirmRemovals={confirmRemovals}
              onConfirmRemovals={setConfirmRemovals}
              renames={Object.keys(renames).length}
            />
          )}
        </SheetBody>
        <SheetFooter className="flex-row justify-between gap-2">
          {jobId ? (
            <Button variant="outline" className="ml-auto" onClick={onClose}>
              {t('actions.close')}
            </Button>
          ) : (
            <>
              <Button
                variant="outline"
                onClick={() =>
                  index === 0
                    ? onClose()
                    : setStep(step === 'confirm' && plan && plan.variables.length + plan.linkReferences.length === 0 ? 'review' : STEPS[index - 1])
                }
              >
                {index === 0 ? t('actions.cancel') : t('solutions.wizard.back')}
              </Button>
              {step === 'confirm' ? (
                <Button
                  disabled={!canGo.confirm || m.importPackage.isPending}
                  onClick={() =>
                    m.importPackage.mutate(
                      {
                        source: source!,
                        environment: target,
                        choices: { managed, variables: values, linkReferences: links, confirmRemovals, renames, decisions, ...(Object.keys(settings).length ? { settings } : {}) },
                      },
                      { onSuccess: (r) => setJobId(r.jobId), onError: (err) => toastApiError(err, t) },
                    )
                  }
                >
                  <PackageOpen className="h-4 w-4" /> {t('solutions.wizard.import')}
                </Button>
              ) : (
                <Button
                  disabled={!canGo[step] || planning}
                  // Nothing to fill in: the values step is skipped.
                  onClick={() => go(step === 'review' && plan && plan.variables.length + plan.linkReferences.length === 0 ? 'confirm' : STEPS[index + 1])}
                >
                  {t('solutions.wizard.next')}
                </Button>
              )}
            </>
          )}
        </SheetFooter>
      </SheetContent>
    </Sheet>
  );
}

function SourceStep({ onPick, picked }: { onPick: (s: PackageSource, name: string) => void; picked: string }) {
  const { t } = useTranslation();
  const m = usePackageMutations();
  const catalog = useCatalog();
  const [name, setName] = useState('');
  const [version, setVersion] = useState('');
  const entry = catalog.data?.find((c) => c.latest.uniqueName === name);
  return (
    <div className="flex flex-col gap-5">
      <section className="flex flex-col gap-2 rounded-md border p-4">
        <h3 className="flex items-center gap-2 text-sm font-medium">
          <Upload className="h-4 w-4" aria-hidden /> {t('solutions.wizard.source.file')}
        </h3>
        <Input
          type="file"
          accept=".zip,application/zip"
          aria-label={t('deployments.packages.importTitle')}
          disabled={m.upload.isPending}
          onChange={(e) => {
            const file = e.target.files?.[0];
            if (!file) return;
            m.upload.mutate(file, { onSuccess: (r) => onPick({ uploadId: r.uploadId }, file.name), onError: (err) => toastApiError(err, t) });
          }}
        />
        {m.upload.isPending ? <p className="text-xs text-muted-foreground">{t('solutions.wizard.source.uploading')}</p> : null}
      </section>
      {catalog.data && catalog.data.length > 0 ? (
        <section className="flex flex-col gap-2 rounded-md border p-4">
          <h3 className="flex items-center gap-2 text-sm font-medium">
            <Library className="h-4 w-4" aria-hidden /> {t('solutions.wizard.source.catalogue')}
          </h3>
          <div className="flex flex-col gap-2 sm:flex-row">
            <Select value={name} onValueChange={(v) => (setName(v), setVersion(catalog.data!.find((c) => c.latest.uniqueName === v)!.latest.version))}>
              <SelectTrigger className="sm:flex-1" aria-label={t('solutions.wizard.source.solution')}>
                <SelectValue placeholder={t('solutions.wizard.source.solution')} />
              </SelectTrigger>
              <SelectContent>
                {catalog.data.map((c) => (
                  <SelectItem key={c.latest.uniqueName} value={c.latest.uniqueName}>
                    {c.latest.displayName}
                    {c.installed ? ` · ${t('solutions.wizard.source.installed', { version: c.installed })}` : ''}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
            {entry ? (
              <Select value={version} onValueChange={setVersion}>
                <SelectTrigger className="sm:w-36" aria-label={t('solutions.versions.number')}>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {entry.versions.map((v) => (
                    <SelectItem key={v} value={v}>
                      {v}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            ) : null}
            <Button variant="outline" disabled={!entry || !version} onClick={() => onPick({ catalogName: name, catalogVersion: version }, `${entry!.latest.displayName} ${version}`)}>
              {t('solutions.wizard.source.use')}
            </Button>
          </div>
        </section>
      ) : null}
      {picked ? (
        <p className="flex items-center gap-2 text-sm">
          <Check className="h-4 w-4 text-success" aria-hidden /> {t('solutions.wizard.source.picked', { name: picked })}
        </p>
      ) : null}
    </div>
  );
}

function TargetStep({ environments, target, onPick, onCreated }: {
  environments: Environment[];
  target: string;
  onPick: (id: string) => void;
  onCreated: (e: Environment) => void;
}) {
  const { t } = useTranslation();
  const add = useAddEnvironment();
  const [name, setName] = useState('');
  const [preparing, setPreparing] = useState<string | null>(null);
  /** In a workspace in git a new environment's branch is made by a job: it is a target once it opens. */
  const whenReady = async (made: Environment) => {
    setPreparing(made.name);
    try {
      const open = (e: Environment) => e.ready && !!e.headCommit;
      for (let i = 0; !open(made) && i < 180; i++) {
        await new Promise((r) => setTimeout(r, 1000));
        made = (await api.get<{ environments: Environment[] }>('/admin/environments')).environments.find((e) => e.id === made.id) ?? made;
      }
      if (open(made)) onCreated(made);
      else toast.error(t('environments.errors.notReady', { detail: made.name }));
    } finally {
      setPreparing(null);
    }
  };
  const open = environments.filter((e) => e.ready !== false && e.isMember && e.purpose !== 'feature');
  return (
    <div className="flex flex-col gap-4">
      <fieldset className="flex flex-col gap-2">
        <legend className="mb-1 text-sm font-medium">{t('solutions.wizard.target.pick')}</legend>
        {open.map((e) => (
          <label key={e.id} className={cn('flex cursor-pointer items-center gap-3 rounded-md border p-3 text-sm', target === e.id && 'border-primary')}>
            <input type="radio" name="import-target" checked={target === e.id} onChange={() => onPick(e.id)} />
            <span className="font-medium">{e.name}</span>
            {e.isProduction ? <Badge tone="destructive">{t('solutions.overview.production')}</Badge> : null}
            {(e.requiredApprovals ?? 0) > 0 ? <Badge tone="outline">{t('solutions.wizard.target.gated')}</Badge> : null}
          </label>
        ))}
      </fieldset>
      <form
        className="flex flex-col gap-2 rounded-md border border-dashed p-3"
        onSubmit={(e) => {
          e.preventDefault();
          add.mutate({ name: name.trim(), empty: true }, { onSuccess: (created) => (setName(''), void whenReady(created)), onError: (err) => toastApiError(err, t) });
        }}
      >
        <Label htmlFor="import-new-env" className="flex items-center gap-2">
          <FilePlus2 className="h-4 w-4" aria-hidden /> {t('solutions.wizard.target.new')}
        </Label>
        <p className="text-xs text-muted-foreground">{t('solutions.wizard.target.newHint')}</p>
        <div className="flex gap-2">
          <Input id="import-new-env" value={name} maxLength={40} placeholder="hr-trial" onChange={(e) => setName(e.target.value)} />
          <Button type="submit" variant="outline" disabled={!name.trim() || add.isPending || !!preparing}>
            {t('solutions.wizard.target.create')}
          </Button>
        </div>
        {preparing ? (
          <p className="flex items-center gap-2 text-xs text-muted-foreground" role="status">
            <Spinner className="h-3 w-3" /> {t('solutions.wizard.target.preparing', { name: preparing })}
          </p>
        ) : null}
      </form>
    </div>
  );
}

const ACTION_TONE = { add: 'secondary', update: 'outline', unchanged: 'outline', takeOver: 'warning', blocked: 'destructive', remove: 'destructive' } as const;

function ReviewStep({ plan, target, renames, decisions, onDecide, unfixable, onRename, settings, onSettings, onNewEnvironment, onInstalled, targetId }: {
  plan: ImportPlan;
  target: Environment;
  renames: Record<string, string>;
  decisions: Record<string, string>;
  onDecide: (id: string, decision: Decision) => void;
  unfixable: ImportPlan['blockers'];
  onRename: (next: Record<string, string>) => void;
  settings: Record<string, Record<string, string>>;
  onSettings: (next: Record<string, Record<string, string>>) => void;
  onNewEnvironment: () => void;
  onInstalled: () => void;
  targetId: string;
}) {
  const { t } = useTranslation();
  const prefix = plan.manifest.publisher?.prefix;
  const has = (key: string) => plan.blockers.some((b) => b.key === key);
  const blocked = plan.items.filter((i) => i.action === 'blocked');
  // ADR 0048: both sides changed it, or it is here outside any solution: someone says which wins.
  const asked = plan.items.filter((i) => i.action !== 'blocked' && (i.choices?.length || i.settings?.length));
  const missing = plan.blockers.filter((b) => b.key === 'environments.errors.solutionRequired');
  return (
    <div className="flex flex-col gap-5">
      <p className="text-sm">
        {plan.installed
          ? t('solutions.wizard.review.upgrade', { name: plan.manifest.displayName, from: plan.installed, to: plan.manifest.version, environment: target.name })
          : t('solutions.wizard.review.install', { name: plan.manifest.displayName, version: plan.manifest.version, environment: target.name })}
      </p>

      {unfixable.length > 0 ? (
        <Callout tone="destructive" title={t('solutions.wizard.review.cannotImport')}>
          <ul className="list-disc pl-5">
            {unfixable.map((b, i) => (
              <li key={i}>{t(b.key, { detail: b.detail ?? '', defaultValue: b.detail ?? b.key })}</li>
            ))}
          </ul>
        </Callout>
      ) : null}

      {plan.warnings?.length ? (
        <Callout tone="warning" title={t('solutions.wizard.review.warnings')}>
          <ul className="list-disc pl-5">
            {plan.warnings.map((w, i) => (
              <li key={i}>{t(w.key, { detail: w.detail ?? '', defaultValue: w.detail ?? w.key })}</li>
            ))}
          </ul>
        </Callout>
      ) : null}

      {has('environments.errors.importGated') ? (
        <Callout tone="warning" title={t('solutions.wizard.review.gatedTitle', { name: target.name })}>
          <p>{t('solutions.wizard.review.gatedHint')}</p>
          <Button size="sm" variant="outline" className="mt-2" onClick={onNewEnvironment}>
            {t('solutions.wizard.review.otherEnvironment')}
          </Button>
        </Callout>
      ) : null}

      {missing.map((b) => (
        <RequiredSolution key={b.detail} name={b.detail ?? ''} offer={plan.offers.find((o) => o.uniqueName === b.detail)} target={targetId} onInstalled={onInstalled} />
      ))}

      {blocked.length + asked.length > 0 ? (
        <section className="flex flex-col gap-2">
          <h3 className="text-sm font-medium">{t('solutions.wizard.review.decide', { count: blocked.length + asked.length })}</h3>
          <p className="text-xs text-muted-foreground">{t('solutions.wizard.review.decideHint')}</p>
          {blocked.map((i) => (
            <Clash
              key={`${i.kind}/${i.key}`}
              item={i}
              prefix={prefix}
              renames={renames}
              skipped={decisions[`${i.kind}/${i.key}`] === 'skip'}
              onSkip={() => onDecide(`${i.kind}/${i.key}`, 'skip')}
              onRename={onRename}
              onNewEnvironment={onNewEnvironment}
            />
          ))}
          <ul className="flex flex-col gap-1.5">
            {asked.map((i) => (
              <PlanRow
                key={`${i.kind}/${i.key}`}
                item={i}
                decision={decisions[`${i.kind}/${i.key}`]}
                onDecide={(d) => onDecide(`${i.kind}/${i.key}`, d)}
                given={settings[`${i.kind}/${i.key}`]}
                onSettings={(values) => onSettings({ ...settings, [`${i.kind}/${i.key}`]: values })}
              />
            ))}
          </ul>
        </section>
      ) : null}

      <section className="flex flex-col gap-2">
        <h3 className="text-sm font-medium">{t('solutions.wizard.review.items', { count: plan.items.length - blocked.length - asked.length })}</h3>
        <ul className="flex flex-col gap-1.5">
          {plan.items.filter((i) => i.action !== 'blocked' && !asked.includes(i)).map((i) => (
            <PlanRow key={`${i.kind}/${i.key}`} item={i} />
          ))}
        </ul>
      </section>

      {plan.removed.length > 0 ? (
        <section className="flex flex-col gap-2">
          <h3 className="text-sm font-medium">{t('deployments.packages.removed', { count: plan.removed.length })}</h3>
          <ul className="flex flex-col gap-1.5">
            {plan.removed.map((i) => (
              <PlanRow key={`${i.kind}/${i.key}`} item={i} />
            ))}
          </ul>
        </section>
      ) : null}
    </div>
  );
}

function PlanRow({ item, decision, onDecide, given, onSettings }: {
  item: PackageItem;
  decision?: string;
  onDecide?: (d: Decision) => void;
  given?: Record<string, string>;
  onSettings?: (values: Record<string, string>) => void;
}) {
  const { t } = useTranslation();
  const weighed = item.current !== undefined && item.current !== null;
  const head = (
    <span className="flex min-w-0 flex-wrap items-center gap-2 text-sm">
      <Badge tone="outline">{t(`deployments.kinds.${item.kind}`, { defaultValue: item.kind })}</Badge>
      <span className="min-w-0 [overflow-wrap:anywhere]">{item.label ?? item.key}</span>
      {item.renamedFrom ? <span className="text-xs text-muted-foreground">{t('solutions.wizard.review.renamedFrom', { from: item.renamedFrom })}</span> : null}
      {item.localEdit ? <span className="text-xs text-warning-text">{t('solutions.wizard.review.editedHere')}</span> : null}
      <Badge tone={ACTION_TONE[item.action]} className="ml-auto">
        {t(`deployments.packages.actions.${item.action}`)}
      </Badge>
    </span>
  );
  const choices = item.choices?.filter((c): c is 'take' | 'keep' => c === 'take' || c === 'keep') ?? [];
  return (
    <li className={cn('rounded-md border px-3 py-2', onDecide && !decision && 'border-warning/60')}>
      {weighed ? (
        <details open={!!onDecide}>
          <summary className="cursor-pointer list-none">{head}</summary>
          <FieldDiff before={item.current} after={item.value} />
        </details>
      ) : (
        head
      )}
      {onDecide && choices.length ? (
        <div role="radiogroup" aria-label={t('solutions.wizard.review.decideFor', { name: item.label ?? item.key })} className="mt-2 flex flex-wrap gap-2">
          {choices.map((c) => (
            <Button key={c} type="button" size="sm" role="radio" aria-checked={decision === c} variant={decision === c ? 'default' : 'outline'} onClick={() => onDecide(c)}>
              {decision === c ? <Check className="h-3.5 w-3.5" /> : null} {t(`solutions.wizard.review.choices.${c}`)}
            </Button>
          ))}
        </div>
      ) : null}
      {onSettings && item.settings?.length && decision !== 'keep' ? <SettingsNeeded item={item} given={given} onSettings={onSettings} /> : null}
    </li>
  );
}

/** An app's settings that do not fit this platform's plugin: a value each, checked by planning again. */
function SettingsNeeded({ item, given, onSettings }: { item: PackageItem; given?: Record<string, string>; onSettings: (values: Record<string, string>) => void }) {
  const { t } = useTranslation();
  const [values, setValues] = useState<Record<string, string>>(given ?? {});
  const needed = item.settings ?? [];
  return (
    <form
      className="mt-2 flex flex-col gap-2 rounded-md bg-muted/40 p-2"
      onSubmit={(e) => {
        e.preventDefault();
        onSettings({ ...given, ...values });
      }}
    >
      <p className="text-xs text-muted-foreground">{t('solutions.wizard.review.settingsHint')}</p>
      {needed.map((s) => (
        <label key={s.pointer} className="flex flex-col gap-1 text-xs">
          <span className="font-medium [overflow-wrap:anywhere]">{s.pointer.replace(/^\//, '').replaceAll('/', ' › ')}</span>
          <span className="text-muted-foreground [overflow-wrap:anywhere]">{s.message}</span>
          <Input value={values[s.pointer] ?? ''} maxLength={4000} onChange={(e) => setValues((was) => ({ ...was, [s.pointer]: e.target.value }))} />
        </label>
      ))}
      <Button type="submit" size="sm" variant="outline" className="self-start" disabled={needed.some((s) => !values[s.pointer]?.trim())}>
        {t('solutions.wizard.review.checkSettings')}
      </Button>
    </form>
  );
}

/** An item another solution owns here: renamed when it can be, otherwise a new environment is the way. */
/** A new key for a clashing item: the publisher's prefix, else a suffix. A site users' role key takes no dash. */
function suggestRename(kind: string, key: string, prefix: string | undefined) {
  const role = kind === 'user-auth' && key.startsWith('role:');
  const [head, name] = role ? ['role:', key.slice(5)] : ['', key];
  const sep = role ? '_' : '-';
  const carries = !!prefix && (name.startsWith(`${prefix}-`) || name.startsWith(`${prefix}_`));
  return prefix && !carries ? `${head}${prefix}${sep}${name}` : `${head}${name}${sep}2`;
}

function Clash({ item, prefix, renames, skipped, onSkip, onRename, onNewEnvironment }: {
  item: PackageItem;
  prefix: string | undefined;
  renames: Record<string, string>;
  skipped: boolean;
  onSkip: () => void;
  onRename: (next: Record<string, string>) => void;
  onNewEnvironment: () => void;
}) {
  const { t } = useTranslation();
  const id = `${item.kind}/${item.key}`;
  const [to, setTo] = useState(renames[id] ?? suggestRename(item.kind, item.key, prefix));
  return (
    <div className="flex flex-col gap-2 rounded-md border border-destructive/40 p-3 text-sm">
      <span className="flex flex-wrap items-center gap-2">
        <AlertTriangle className="h-4 w-4 text-destructive" aria-hidden />
        <Badge tone="outline">{t(`deployments.kinds.${item.kind}`, { defaultValue: item.kind })}</Badge>
        <span className="font-medium [overflow-wrap:anywhere]">{item.label ?? item.key}</span>
        <span className="text-xs text-muted-foreground">{t('deployments.packages.actions.blocked')}</span>
        <Button type="button" size="sm" variant={skipped ? 'default' : 'ghost'} aria-pressed={skipped} className="ml-auto" onClick={onSkip}>
          {skipped ? <Check className="h-3.5 w-3.5" /> : null} {t('solutions.wizard.review.choices.skip')}
        </Button>
      </span>
      {item.renamable ? (
        <form
          className="flex flex-col gap-2 sm:flex-row sm:items-end"
          onSubmit={(e) => {
            e.preventDefault();
            onRename({ ...renames, [id]: to.trim() });
          }}
        >
          <label className="flex flex-1 flex-col gap-1 text-xs">
            {t('solutions.wizard.review.renameTo')}
            <Input value={to} maxLength={200} onChange={(e) => setTo(e.target.value)} />
          </label>
          <Button type="submit" size="sm" variant="outline" disabled={!to.trim() || to.trim() === item.key || to.includes('/')}>
            {t('solutions.wizard.review.rename')}
          </Button>
        </form>
      ) : (
        <div className="flex flex-wrap items-center gap-2">
          <span className="text-xs text-muted-foreground">{t('solutions.wizard.review.cannotRename')}</span>
          <Button size="sm" variant="outline" onClick={onNewEnvironment}>
            {t('solutions.wizard.review.otherEnvironment')}
          </Button>
        </div>
      )}
    </div>
  );
}

/** A solution the package needs: from the catalogue in one step when it is there and asks for nothing. */
function RequiredSolution({ name, offer, target, onInstalled }: {
  name: string;
  offer: { uniqueName: string; version: string } | undefined;
  target: string;
  onInstalled: () => void;
}) {
  const { t } = useTranslation();
  const m = usePackageMutations();
  const [state, setState] = useState<'idle' | 'running' | 'needsMore'>('idle');
  const install = async () => {
    if (!offer) return;
    const source = { catalogName: offer.uniqueName, catalogVersion: offer.version };
    setState('running');
    try {
      const plan = await m.plan.mutateAsync({ source, environment: target });
      if (plan.blockers.length + plan.variables.length + plan.linkReferences.length + plan.removed.length > 0) {
        setState('needsMore');
        return;
      }
      const { jobId } = await m.importPackage.mutateAsync({
        source, environment: target, choices: { managed: true, variables: {}, linkReferences: {}, confirmRemovals: false },
      });
      const { job } = await waitForJob(jobId);
      if (job.status !== 'Succeeded') throw new Error(job.errorDetail ?? job.status);
      setState('idle');
      onInstalled();
    } catch (err) {
      setState('idle');
      toastApiError(err, t);
    }
  };
  return (
    <Callout tone="warning" title={t('solutions.wizard.review.requires', { name })}>
      {offer ? (
        state === 'needsMore' ? (
          <p>{t('solutions.wizard.review.requiresMore', { name })}</p>
        ) : (
          <Button size="sm" className="mt-1" disabled={state === 'running'} onClick={() => void install()}>
            {state === 'running' ? t('solutions.wizard.review.installing') : t('solutions.wizard.review.installFirst', { name, version: offer.version })}
          </Button>
        )
      ) : (
        <p>{t('solutions.wizard.review.requiresElsewhere', { name })}</p>
      )}
    </Callout>
  );
}

function ValuesStep({ plan, environments, values, links, onValues, onLinks }: {
  plan: ImportPlan;
  environments: Environment[];
  values: Record<string, string>;
  links: Record<string, string>;
  onValues: (v: Record<string, string>) => void;
  onLinks: (v: Record<string, string>) => void;
}) {
  const { t } = useTranslation();
  return (
    <div className="flex flex-col gap-5">
      {plan.variables.length > 0 ? (
        <section className="flex flex-col gap-3">
          <h3 className="text-sm font-medium">{t('solutions.wizard.values.variables')}</h3>
          {plan.variables.map((v) => (
            <div key={v.name} className="flex flex-col gap-1">
              <Label htmlFor={`var-${v.name}`} className="flex items-center gap-2">
                {v.secret ? <Lock className="h-3.5 w-3.5" aria-hidden /> : null}
                <span>{t(v.secret ? 'deployments.packages.secret' : 'deployments.packages.variable', { name: v.name })}</span>
              </Label>
              {v.description ? <p className="text-xs text-muted-foreground">{v.description}</p> : null}
              <Input
                id={`var-${v.name}`}
                type={v.secret ? 'password' : 'text'}
                autoComplete="off"
                value={values[v.name] ?? ''}
                onChange={(e) => onValues({ ...values, [v.name]: e.target.value })}
              />
            </div>
          ))}
        </section>
      ) : null}
      {plan.linkReferences.length > 0 ? (
        <section className="flex flex-col gap-3">
          <h3 className="text-sm font-medium">{t('solutions.wizard.values.links')}</h3>
          {plan.linkReferences.map((r) => (
            <div key={r} className="flex flex-col gap-1">
              <Label>{t('deployments.packages.linkReference', { name: r })}</Label>
              <Select value={links[r] ?? ''} onValueChange={(v) => onLinks({ ...links, [r]: v })}>
                <SelectTrigger aria-label={t('deployments.packages.linkReference', { name: r })}>
                  <SelectValue placeholder={t('solutions.wizard.values.pickEnvironment')} />
                </SelectTrigger>
                <SelectContent>
                  {environments.map((e) => (
                    <SelectItem key={e.id} value={e.id}>
                      {e.name}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </div>
          ))}
        </section>
      ) : null}
    </div>
  );
}

function ConfirmStep({ plan, target, managed, onManaged, confirmRemovals, onConfirmRemovals, renames }: {
  plan: ImportPlan;
  target: Environment;
  managed: boolean;
  onManaged: (v: boolean) => void;
  confirmRemovals: boolean;
  onConfirmRemovals: (v: boolean) => void;
  renames: number;
}) {
  const { t } = useTranslation();
  const count = (action: PackageItem['action']) => plan.items.filter((i) => i.action === action).length;
  return (
    <div className="flex flex-col gap-5">
      <dl className="grid grid-cols-2 gap-3 text-sm sm:grid-cols-4">
        {(['add', 'update', 'takeOver'] as const).map((a) => (
          <div key={a} className="rounded-md border p-3">
            <dt className="text-xs text-muted-foreground">{t(`deployments.packages.actions.${a}`)}</dt>
            <dd className="font-mono text-lg">{count(a)}</dd>
          </div>
        ))}
        <div className="rounded-md border p-3">
          <dt className="text-xs text-muted-foreground">{t('deployments.packages.actions.remove')}</dt>
          <dd className="font-mono text-lg">{plan.removed.length}</dd>
        </div>
      </dl>
      <p className="text-sm">
        {t('solutions.wizard.confirm.summary', { name: plan.manifest.displayName, version: plan.manifest.version, environment: target.name })}
        {renames > 0 ? ` ${t('solutions.wizard.confirm.renamed', { count: renames })}` : ''}
        {plan.mediaFiles ? ` ${t('solutions.wizard.confirm.media', { count: plan.mediaFiles, size: formatSize(plan.mediaBytes ?? 0) })}` : ''}
      </p>
      <label className="flex items-start gap-2 text-sm">
        <Checkbox checked={managed} onCheckedChange={(v) => onManaged(v === true)} className="mt-0.5" />
        <span>
          <span className="font-medium">{t('solutions.wizard.confirm.managed')}</span>
          <span className="block text-xs text-muted-foreground">{t('solutions.wizard.confirm.managedHint')}</span>
        </span>
      </label>
      {plan.removed.length > 0 ? (
        <label className="flex items-start gap-2 rounded-md border border-destructive/40 p-3 text-sm">
          <Checkbox checked={confirmRemovals} onCheckedChange={(v) => onConfirmRemovals(v === true)} className="mt-0.5" />
          <span>
            {t('deployments.packages.confirmRemovals')}
            <span className="block text-xs text-muted-foreground">{plan.removed.map((r) => r.label ?? r.key).join(', ')}</span>
          </span>
        </label>
      ) : null}
    </div>
  );
}
