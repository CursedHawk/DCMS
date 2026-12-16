import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { platformApi } from '../../lib/api';

/** A plugin version the platform has released (ADR 0047) and when its support ends. */
export interface PluginRelease {
  pluginId: string;
  version: string;
  major: number;
  source: string;
  publishedAt: string;
  previousSupportDays: number;
  /** Set by the release that superseded it. */
  supportEndsAt: string | null;
  /** An operator's date instead; null keeps the release's own. */
  supportEndsOverride: string | null;
  overriddenBy: string | null;
  overriddenAt: string | null;
}

const KEY = ['plugin-releases'];

export function usePluginReleases() {
  return useQuery({
    queryKey: KEY,
    queryFn: () => platformApi.get<PluginRelease[]>('/plugins/releases'),
  });
}

/** Null resets the release to its own date. */
export function useSetSupportEnd() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({
      pluginId,
      version,
      endsAt,
    }: {
      pluginId: string;
      version: string;
      endsAt: string | null;
    }) =>
      platformApi.put<void>(
        `/plugins/releases/${encodeURIComponent(pluginId)}/${encodeURIComponent(version)}/support`,
        { endsAt },
      ),
    onSuccess: () => void qc.invalidateQueries({ queryKey: KEY }),
  });
}
