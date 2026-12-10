import { QueryObserver, type QueryKey } from '@tanstack/react-query';
import type { TFunction } from 'i18next';
import { toast } from 'sonner';
import type { JobDetail } from '@dcms/ui';
import { api } from '../../lib/api';
import { queryClient } from '../../lib/queryClient';
import { jobKey, type Job } from './api';
import { jobText } from './text';

export const TERMINAL_JOB = new Set(['Succeeded', 'Failed', 'Canceled']);

/**
 * Resolves with the job once it has ended on the server (ADR 0024), whatever its outcome; the
 * notification hub patches the query as it moves, and a slow re-check covers a push lost while
 * the socket was down.
 */
export function waitForJob(jobId: string, { signal, limitMs = 10 * 60_000 }: { signal?: AbortSignal; limitMs?: number } = {}): Promise<JobDetail> {
  const observer = new QueryObserver(queryClient, {
    queryKey: jobKey(jobId),
    queryFn: () => api.get<JobDetail>(`/admin/jobs/${jobId}`),
  });
  return new Promise((resolve, reject) => {
    const finish = (detail?: JobDetail, error?: Error) => {
      unsubscribe();
      clearInterval(recheck);
      clearTimeout(limit);
      signal?.removeEventListener('abort', aborted);
      if (error) reject(error);
      else resolve(detail!);
    };
    const unsubscribe = observer.subscribe((result) => {
      if (result.data && TERMINAL_JOB.has(result.data.job.status)) finish(result.data);
    });
    const recheck = setInterval(() => void observer.refetch(), 15_000);
    const limit = setTimeout(() => finish(undefined, new Error('The job did not finish in time.')), limitMs);
    const aborted = () => finish(undefined, new DOMException('Stopped waiting.', 'AbortError'));
    if (signal?.aborted) return aborted();
    signal?.addEventListener('abort', aborted);
    void observer.refetch();
  });
}

/** What a git or package job changes (ADR 0045 part 2): refetched once it has ended. */
export const SOLUTION_KEYS: QueryKey[] = [['environments'], ['solutions']];

/**
 * A quick job (a commit, an install, a move) followed by a toast until it ends: the page stays
 * usable, and the jobs ring keeps it after the toast goes. Resolves with the final job.
 */
export function followJob(t: TFunction, jobId: string, labels: { loading: string; success: string }): Promise<Job> {
  const done = waitForJob(jobId).then(async ({ job }) => {
    await Promise.all(SOLUTION_KEYS.map((queryKey) => queryClient.invalidateQueries({ queryKey })));
    if (job.status !== 'Succeeded') throw new Error(jobText(t, job).detail ?? t(`jobs.status.${job.status}`));
    return job;
  });
  toast.promise(done, { loading: labels.loading, success: labels.success, error: (e: Error) => e.message });
  return done;
}
