import { useNavigate } from '@tanstack/react-router';
import { Download, Lock, Star, Trash2 } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { Badge, Button, Card, CardContent, Input, Label, SectionHeader, Textarea, toastApiError, useConfirm } from '@dcms/ui';
import { followJob } from '../jobs/wait';
import {
  type Environment,
  type Solution,
  uninstallPlan,
  usePackageMutations,
  useSolutionMutations,
  useSolutionVariables,
} from '../environments/api';
import { CreatePublisher, PublisherPicker } from '../environments/PackagesPanel';

const SOLUTIONS: string = '/solutions';

/**
 * A solution's own settings: what people call it, its publisher, whether new items join it here,
 * where it is installed (install and uninstall per environment), and deleting it once it is
 * installed nowhere.
 */
export function SettingsTab({ solution, environments, here, preferred, canManage }: {
  solution: Solution;
  environments: Environment[];
  here: Environment | undefined;
  preferred: boolean;
  canManage: boolean;
}) {
  const { t } = useTranslation();
  const m = useSolutionMutations();
  const fail = (err: unknown) => toastApiError(err, t);
  return (
    <div className="flex flex-col gap-8">
      {!solution.isMain ? <About solution={solution} canManage={canManage} /> : null}

      {!solution.isMain && canManage ? (
        <section className="flex flex-col gap-3">
          <SectionHeader title={t('deployments.publishers.publisher')} description={t('solutions.settings.publisherHint')} />
          <PublisherPicker solution={solution} />
          <CreatePublisher />
        </section>
      ) : null}

      {canManage && here && (solution.isMain || solution.installedHere) ? (
        <section className="flex flex-col gap-3">
          <SectionHeader title={t('solutions.settings.preferredTitle')} description={t('solutions.settings.preferredHint', { name: here.name })} />
          {preferred ? (
            <p className="flex items-center gap-2 text-sm">
              <Star className="h-4 w-4" aria-hidden /> {t('solutions.settings.isPreferred', { name: here.name })}
            </p>
          ) : (
            <div>
              <Button variant="outline" disabled={m.prefer.isPending} onClick={() => m.prefer.mutate(solution.isMain ? null : solution.id, { onError: fail })}>
                <Star className="h-4 w-4" /> {t('deployments.solutions.makePreferred')}
              </Button>
            </div>
          )}
        </section>
      ) : null}

      {!solution.isMain && solution.installedHere ? <Variables solution={solution} canManage={canManage} /> : null}

      {!solution.isMain ? <Installs solution={solution} environments={environments} canManage={canManage} /> : null}

      {!solution.isMain && canManage ? <Danger solution={solution} /> : null}
    </div>
  );
}

function About({ solution, canManage }: { solution: Solution; canManage: boolean }) {
  const { t } = useTranslation();
  const { update } = useSolutionMutations();
  const [name, setName] = useState(solution.displayName);
  const [description, setDescription] = useState(solution.description ?? '');
  const changed = name.trim() !== solution.displayName || description.trim() !== (solution.description ?? '');
  return (
    <section className="flex flex-col gap-3">
      <SectionHeader title={t('solutions.settings.about')} />
      <form
        className="flex max-w-xl flex-col gap-3"
        onSubmit={(e) => {
          e.preventDefault();
          update.mutate(
            { id: solution.id, displayName: name.trim(), description: description.trim() },
            { onSuccess: () => toast.success(t('solutions.settings.saved')), onError: (err) => toastApiError(err, t) },
          );
        }}
      >
        <div className="flex flex-col gap-1">
          <Label htmlFor="solution-display-name">{t('deployments.solutions.displayName')}</Label>
          <Input id="solution-display-name" value={name} maxLength={200} disabled={!canManage} onChange={(e) => setName(e.target.value)} />
        </div>
        <div className="flex flex-col gap-1">
          <Label htmlFor="solution-unique-name">{t('deployments.solutions.uniqueName')}</Label>
          <Input id="solution-unique-name" className="font-mono" value={solution.uniqueName} readOnly disabled />
          <p className="text-xs text-muted-foreground">{t('solutions.settings.uniqueNameFixed')}</p>
        </div>
        <div className="flex flex-col gap-1">
          <Label htmlFor="solution-about">{t('solutions.descriptionLabel')}</Label>
          <Textarea id="solution-about" rows={3} value={description} maxLength={2000} disabled={!canManage} onChange={(e) => setDescription(e.target.value)} />
        </div>
        {canManage ? (
          <div>
            <Button type="submit" disabled={!changed || !name.trim() || update.isPending}>
              {t('actions.save')}
            </Button>
          </div>
        ) : null}
      </form>
    </section>
  );
}

/** Every environment, and whether the solution is there: installed by a job, taken out after a review. */
function Installs({ solution, environments, canManage }: { solution: Solution; environments: Environment[]; canManage: boolean }) {
  const { t } = useTranslation();
  const m = useSolutionMutations();
  const packages = usePackageMutations();
  const confirm = useConfirm();
  const fail = (err: unknown) => toastApiError(err, t);

  const uninstall = async (e: Environment) => {
    const plan = await uninstallPlan(solution.id, e.id).catch((err: unknown) => (fail(err), null));
    if (!plan) return;
    if (plan.blockers.length > 0) {
      toast.error(t('deployments.packages.uninstallBlocked', { what: plan.blockers.map((b) => b.detail).join(', ') }));
      return;
    }
    const ok = await confirm({
      title: t('deployments.packages.uninstallTitle', { name: solution.displayName, environment: e.name }),
      description: t('deployments.packages.uninstallBody', { count: plan.removed.length, items: plan.removed.map((r) => r.label ?? r.key).join(', ') }),
      confirmLabel: t('deployments.packages.uninstall'),
      destructive: true,
    });
    if (!ok) return;
    packages.uninstall.mutate(
      { solution: solution.id, environment: e.id },
      {
        onSuccess: ({ jobId }) =>
          void followJob(t, jobId, { loading: t('jobs.kinds.solutionsUninstall.title'), success: t('solutions.settings.uninstalled', { name: e.name }) }).catch(() => undefined),
        onError: fail,
      },
    );
  };

  return (
    <section className="flex flex-col gap-3">
      <SectionHeader title={t('solutions.settings.installsTitle')} description={t('solutions.settings.installsHint')} />
      <Card>
        <CardContent className="divide-y p-0">
          {environments.map((e) => {
            const install = solution.installs.find((i) => i.environmentId === e.id);
            return (
              <div key={e.id} className="flex flex-wrap items-center gap-2 p-3 text-sm">
                <span className="font-medium">{e.name}</span>
                {install?.version ? <Badge tone="outline" className="font-mono">v{install.version}</Badge> : null}
                {install?.managed ? <Badge tone="outline">{t('solutions.managed')}</Badge> : null}
                {!install ? <span className="text-muted-foreground">{t('solutions.settings.notInstalled')}</span> : null}
                <span className="flex-1" />
                {canManage && !install ? (
                  <Button
                    size="sm"
                    variant="outline"
                    disabled={m.install.isPending}
                    onClick={() =>
                      m.install.mutate(
                        { id: solution.id, environment: e.id },
                        {
                          onSuccess: ({ jobId }) =>
                            void followJob(t, jobId, { loading: t('jobs.kinds.solutionsInstall.title'), success: t('solutions.settings.installed', { name: e.name }) }).catch(
                              () => undefined,
                            ),
                          onError: fail,
                        },
                      )
                    }
                  >
                    <Download className="h-4 w-4" /> {t('solutions.settings.install')}
                  </Button>
                ) : null}
                {canManage && install ? (
                  <Button size="sm" variant="ghost" disabled={packages.uninstall.isPending} onClick={() => void uninstall(e)}>
                    <Trash2 className="h-4 w-4" /> {t('deployments.packages.uninstall')}
                  </Button>
                ) : null}
              </div>
            );
          })}
        </CardContent>
      </Card>
    </section>
  );
}

function Danger({ solution }: { solution: Solution }) {
  const { t } = useTranslation();
  const { remove } = useSolutionMutations();
  const confirm = useConfirm();
  const navigate = useNavigate();
  const installed = solution.installs.length > 0;
  return (
    <section className="flex flex-col gap-3">
      <SectionHeader title={t('solutions.settings.deleteTitle')} description={t(installed ? 'solutions.settings.deleteInstalled' : 'solutions.settings.deleteHint')} />
      <div>
        <Button
          variant="destructive"
          disabled={installed || remove.isPending}
          onClick={async () => {
            const ok = await confirm({
              title: t('solutions.settings.deleteConfirm', { name: solution.displayName }),
              description: t('solutions.settings.deleteHint'),
              confirmLabel: t('actions.delete'),
              destructive: true,
            });
            if (!ok) return;
            remove.mutate(solution.id, {
              onSuccess: ({ jobId }) =>
                void followJob(t, jobId, { loading: t('jobs.kinds.solutionsDelete.title'), success: t('solutions.settings.deleted') })
                  .then(() => navigate({ to: SOLUTIONS }))
                  .catch(() => undefined),
              onError: (err) => toastApiError(err, t),
            });
          }}
        >
          <Trash2 className="h-4 w-4" /> {t('solutions.settings.delete')}
        </Button>
      </div>
    </section>
  );
}

/**
 * What the solution's variables mean (part 2): which ones there are comes from its items; this is
 * what an import of it shows beside each, and the value it offers first. Saved on the solution and
 * carried in its manifest from the next commit or version.
 */
function Variables({ solution, canManage }: { solution: Solution; canManage: boolean }) {
  const { t } = useTranslation();
  const variables = useSolutionVariables(solution.id);
  const { update } = useSolutionMutations();
  const [edits, setEdits] = useState<Record<string, { description: string | null; default: string | null }>>({});
  const list = variables.data ?? [];
  if (list.length === 0) return null;
  const value = (name: string) => edits[name] ?? { description: list.find((v) => v.name === name)?.description ?? null, default: list.find((v) => v.name === name)?.default ?? null };
  const set = (name: string, patch: Partial<{ description: string | null; default: string | null }>) =>
    setEdits((was) => ({ ...was, [name]: { ...value(name), ...patch } }));
  return (
    <section className="flex flex-col gap-3">
      <SectionHeader title={t('solutions.settings.variablesTitle')} description={t('solutions.settings.variablesHint')} />
      <form
        className="flex flex-col gap-3"
        onSubmit={(e) => {
          e.preventDefault();
          update.mutate(
            { id: solution.id, variables: Object.fromEntries(list.map((v) => [v.name, value(v.name)])) },
            { onSuccess: () => (setEdits({}), toast.success(t('solutions.settings.saved'))), onError: (err) => toastApiError(err, t) },
          );
        }}
      >
        <Card>
          <CardContent className="divide-y p-0">
            {list.map((v) => (
              <div key={v.name} className="grid grid-cols-1 gap-2 p-3 text-sm md:grid-cols-[12rem_1fr_14rem] md:items-start">
                <span className="flex items-center gap-1.5 font-mono text-xs [overflow-wrap:anywhere]">
                  {v.secret ? <Lock className="h-3.5 w-3.5 shrink-0" aria-label={t('solutions.settings.secret')} /> : null}
                  {v.name}
                  {!v.used ? <Badge tone="outline">{t('solutions.settings.unused')}</Badge> : null}
                </span>
                <Input
                  aria-label={t('solutions.settings.variableDescription', { name: v.name })}
                  placeholder={t('solutions.settings.variableDescriptionPlaceholder')}
                  value={value(v.name).description ?? ''}
                  maxLength={1000}
                  disabled={!canManage}
                  onChange={(e) => set(v.name, { description: e.target.value || null })}
                />
                {v.secret ? (
                  <span className="text-xs text-muted-foreground">{t('solutions.settings.secretNoDefault')}</span>
                ) : (
                  <Input
                    aria-label={t('solutions.settings.variableDefault', { name: v.name })}
                    placeholder={t('solutions.settings.variableDefaultPlaceholder')}
                    value={value(v.name).default ?? ''}
                    maxLength={4000}
                    disabled={!canManage}
                    onChange={(e) => set(v.name, { default: e.target.value || null })}
                  />
                )}
              </div>
            ))}
          </CardContent>
        </Card>
        {canManage ? (
          <div>
            <Button type="submit" variant="outline" disabled={Object.keys(edits).length === 0 || update.isPending}>
              {t('actions.save')}
            </Button>
          </div>
        ) : null}
      </form>
    </section>
  );
}
