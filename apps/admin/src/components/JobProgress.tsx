import { useQueryClient, type QueryKey } from '@tanstack/react-query';
import { AlertCircle, CheckCircle2, Loader2, RotateCcw } from 'lucide-react';
import { useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, Progress, jobFraction } from '@dcms/ui';
import { useJob, useRetryJob, type Job } from '../features/jobs/api';
import { jobText } from '../features/jobs/text';
import { SOLUTION_KEYS } from '../features/jobs/wait';

/**
 * A background job followed in place (ADR 0045 part 2): its title, stage and progress while it
 * runs, its error and a retry when it fails. `onDone` runs once, when it has ended, with the
 * final job; the queries it changes are refetched first.
 */
export function JobProgress({
  jobId,
  onDone,
  invalidate = SOLUTION_KEYS,
}: {
  jobId: string;
  onDone?: (job: Job) => void;
  invalidate?: QueryKey[];
}) {
  const { t } = useTranslation();
  const qc = useQueryClient();
  const { data } = useJob(jobId);
  const retry = useRetryJob();
  const settled = useRef<string | null>(null);
  const job = data?.job;
  const ended = job && ['Succeeded', 'Failed', 'Canceled'].includes(job.status);

  useEffect(() => {
    if (!job || !ended || settled.current === job.status) return;
    settled.current = job.status;
    void Promise.all(invalidate.map((queryKey) => qc.invalidateQueries({ queryKey }))).then(() => onDone?.(job));
    // Ending is a one-way edge (a retry starts it again under the same id).
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [ended, job?.status]);

  if (!job) {
    return (
      <div className="flex items-center gap-2 text-sm text-muted-foreground" role="status">
        <Loader2 className="h-4 w-4 animate-spin" aria-hidden />
        {t('jobs.status.Queued')}
      </div>
    );
  }
  const text = jobText(t, job);
  return (
    <div className="space-y-2 rounded-lg border p-3" role="status" aria-live="polite" data-testid="job-progress">
      <div className="flex items-center gap-2 text-sm">
        {job.status === 'Succeeded' ? (
          <CheckCircle2 className="h-4 w-4 shrink-0 text-success-foreground" aria-hidden />
        ) : job.status === 'Failed' || job.status === 'Canceled' ? (
          <AlertCircle className="h-4 w-4 shrink-0 text-destructive" aria-hidden />
        ) : (
          <Loader2 className="h-4 w-4 shrink-0 animate-spin text-muted-foreground" aria-hidden />
        )}
        <span className="min-w-0 flex-1 truncate font-medium">{text.title}</span>
        <span className="shrink-0 text-xs text-muted-foreground">{t(`jobs.status.${job.status}`)}</span>
      </div>
      {job.status === 'Failed' ? (
        <div className="flex flex-wrap items-center gap-2">
          <p className="min-w-0 flex-1 text-sm text-destructive">{text.detail}</p>
          {job.retryable && (
            <Button
              size="sm"
              variant="outline"
              disabled={retry.isPending}
              onClick={() => {
                settled.current = null;
                retry.mutate(job.id);
              }}
            >
              <RotateCcw className="mr-1.5 h-3.5 w-3.5" aria-hidden />
              {t('jobs.retry')}
            </Button>
          )}
        </div>
      ) : job.status !== 'Succeeded' ? (
        <>
          <Progress value={jobFraction(job) ?? (job.status === 'Running' ? 0.5 : 0)} label={text.title} />
          {text.detail && <p className="text-xs text-muted-foreground">{text.detail}</p>}
        </>
      ) : null}
    </div>
  );
}
