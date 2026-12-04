import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { platformApi } from '../../lib/api';

export type SettingValue = number | boolean | string | string[];

/** One platform setting (ADR 0043), as platform-api lists them: the catalogue plus the override. */
export interface PlatformSetting {
  key: string;
  group: string;
  title: string;
  description: string;
  kind: 'int' | 'bool' | 'enum' | 'text' | 'list';
  default: SettingValue;
  min: number | null;
  max: number | null;
  options: string[] | null;
  /** The override; null is the default. */
  value: SettingValue | null;
  updatedAt: string | null;
  updatedBy: string | null;
}

const KEY = ['platform-settings'];

export function usePlatformSettings() {
  return useQuery({ queryKey: KEY, queryFn: () => platformApi.get<PlatformSetting[]>('/settings') });
}

/** Only the keys given change; null resets one to the default. Every service has them within a minute, most at once. */
export function useSetPlatformSettings() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (values: Record<string, SettingValue | null>) => platformApi.put<void>('/settings', { values }),
    onSuccess: () => void qc.invalidateQueries({ queryKey: KEY }),
  });
}
