import { useMutation, useQuery } from '@tanstack/react-query';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import {
  Button,
  Callout,
  CenteredSpinner,
  Dialog,
  DialogBody,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  toastApiError,
} from '@dcms/ui';
import { api } from '../../lib/api';
import { JobProgress } from '../../components/JobProgress';

/** What upgrading an app would do (ADR 0047): GET /admin/plugins/instances/{id}/upgrade. */
export interface UpgradePlan {
  instanceId: string;
  slug: string;
  pluginId: string;
  from: string;
  to: string;
  needed: boolean;
  config: unknown;
  decisions: string[];
  problems: string[];
}

/** Negative, zero or positive as `a` is older than, the same as or newer than `b` (major.minor.patch). */
export function compareVersions(a: string, b: string): number {
  const pa = a.split('.').map(Number);
  const pb = b.split('.').map(Number);
  for (let i = 0; i < 3; i++) {
    const d = (pa[i] ?? 0) - (pb[i] ?? 0);
    if (d !== 0) return d;
  }
  return 0;
}

const PLUGIN_KEYS = [['plugin-instances'], ['plugin-ui'], ['plugin-data'], ['navigation']];

/**
 * Moves an app to the plugin version the platform runs: what changes and what must be decided
 * first, then the upgrade as a job followed in place.
 */
export function UpgradeDialog({
  instanceId,
  appName,
  version,
  open,
  onOpenChange,
}: {
  instanceId: string;
  appName: string;
  version: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
}) {
  const { t } = useTranslation();
  const [jobId, setJobId] = useState<string | null>(null);
  const plan = useQuery({
    queryKey: ['plugin-upgrade', instanceId],
    enabled: open,
    queryFn: () => api.get<UpgradePlan>(`/admin/plugins/instances/${instanceId}/upgrade`),
  });
  const run = useMutation({
    mutationFn: () => api.post<{ jobId: string }>(`/admin/plugins/instances/${instanceId}/upgrade`),
    onSuccess: (res) => setJobId(res.jobId),
    onError: (e) => toastApiError(e, t),
  });
  const p = plan.data;

  return (
    <Dialog
      open={open}
      onOpenChange={(next) => {
        if (!next) setJobId(null);
        onOpenChange(next);
      }}
    >
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{t('plugins.upgradeTitle', { app: appName, version })}</DialogTitle>
          {p?.needed ? (
            <DialogDescription>
              {t('plugins.upgradeIntro', { from: p.from, to: p.to })}
            </DialogDescription>
          ) : null}
        </DialogHeader>
        <DialogBody className="space-y-4">
          {plan.isLoading ? <CenteredSpinner /> : null}
          {p && !p.needed ? (
            <p className="text-sm">{t('plugins.upgradeNothing', { version: p.to })}</p>
          ) : null}
          {p && p.problems.length > 0 ? (
            <Callout tone="destructive" title={t('plugins.upgradeProblems')}>
              <ul className="list-disc space-y-1 pl-5">
                {p.problems.map((x) => (
                  <li key={x}>{x}</li>
                ))}
              </ul>
            </Callout>
          ) : null}
          {p && p.decisions.length > 0 ? (
            <Callout tone="warning" title={t('plugins.upgradeDecisions')}>
              <ul className="list-disc space-y-1 pl-5">
                {p.decisions.map((x) => (
                  <li key={x}>{x}</li>
                ))}
              </ul>
            </Callout>
          ) : null}
          {p?.needed && p.config !== null ? (
            <details className="text-sm">
              <summary className="cursor-pointer font-medium">
                {t('plugins.upgradeSettings')}
              </summary>
              <pre className="mt-2 max-h-64 overflow-auto rounded-md bg-muted p-3 text-xs">
                {JSON.stringify(p.config, null, 2)}
              </pre>
            </details>
          ) : null}
          {jobId ? (
            <JobProgress
              jobId={jobId}
              invalidate={PLUGIN_KEYS}
              onDone={(job) => {
                if (job.status !== 'Succeeded') return;
                toast.success(t('plugins.upgradeDone', { version }));
                onOpenChange(false);
                setJobId(null);
              }}
            />
          ) : null}
        </DialogBody>
        <DialogFooter>
          <Button
            onClick={() => run.mutate()}
            disabled={!p?.needed || p.problems.length > 0 || run.isPending || jobId !== null}
          >
            {t('plugins.upgradeRun')}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
