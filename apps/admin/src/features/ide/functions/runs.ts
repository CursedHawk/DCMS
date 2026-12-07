import { useQuery } from '@tanstack/react-query';
import type { RunSummary } from '@dcms/plugin-functions-admin/src/runsTable';
import { api } from '../../../lib/api';

export type { RunSummary };

/** One page of the history, newest first: `query` is what runsQuery (the Functions app's own) builds. */
export function useRuns(functionsApi: string, query: string, enabled = true) {
  return useQuery({
    queryKey: ['functions-runs', functionsApi, query],
    queryFn: () => api.get<{ items: RunSummary[]; more: boolean }>(`${functionsApi}/runs?${query}`),
    enabled,
  });
}
