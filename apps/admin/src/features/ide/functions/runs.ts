import { useQuery } from '@tanstack/react-query';
import { api } from '../../../lib/api';

export interface RunSummary {
  id: string;
  function: string;
  deployment: number;
  trigger: string;
  status: 'Pending' | 'Running' | 'Succeeded' | 'Failed' | 'Terminated';
  attempts: number;
  error?: string | null;
  durationMs: number;
  createdAt: string;
}

/** One page of the history, newest first: `function` is one function exactly, `search` part of any name or file. */
export function useRuns(functionsApi: string, filter: { function?: string; search?: string; status?: string; page?: number }, enabled = true) {
  const query = new URLSearchParams({ page: String(filter.page ?? 1) });
  if (filter.function) query.set('function', filter.function);
  if (filter.search?.trim()) query.set('search', filter.search.trim());
  if (filter.status) query.set('status', filter.status);
  return useQuery({
    queryKey: ['functions-runs', functionsApi, query.toString()],
    queryFn: () => api.get<{ items: RunSummary[]; more: boolean }>(`${functionsApi}/runs?${query}`),
    enabled,
  });
}
