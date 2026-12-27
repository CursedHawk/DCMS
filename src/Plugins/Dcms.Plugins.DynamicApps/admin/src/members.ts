import { useMutation, useQueryClient } from '@tanstack/react-query';
import { toast, toastApiError } from '@dcms/ui';
import { instancePath, usePluginApi, usePluginT } from '@dcms/plugin-ui';
import { rootKey, type AppConfig, type ChoiceSetDef, type FieldDef, type RecordRow, type RelationshipDef, type TableDef } from './api';

/** A field or a lookup of the table: what a record holds, by api name. */
export interface Member {
  id: string;
  apiName: string;
  label: string;
  field?: FieldDef;
  lookup?: RelationshipDef;
  /** A choice or multi-choice field's options, from its choice set. */
  options?: ChoiceSetDef['options'];
}

export const isChoice = (m: Member) => m.field?.type === 'choice' || m.field?.type === 'multiChoice';

export function membersOf(config: AppConfig, table: TableDef): Member[] {
  return [
    ...table.fields.map((f) => ({
      id: f.id, apiName: f.apiName, label: f.displayName, field: f,
      options: config.choiceSets.find((c) => c.id === f.choiceSetId)?.options,
    })),
    ...config.relationships
      .filter((r) => r.sourceTableId === table.id && r.kind !== 'manyToMany')
      .map((r) => ({ id: r.id, apiName: r.apiName, label: r.displayName ?? r.apiName, lookup: r })),
  ];
}

export function labelOf(member: Member, value: string): string {
  return member.options?.find((o) => o.value === value)?.label ?? value;
}

/** How a stored value reads in a table cell. */
export function display(value: unknown, member: Member, language: string): string {
  if (value === null || value === undefined) return '';
  if (member.lookup) return typeof value === 'object' ? String((value as Record<string, unknown>).id ?? '') : String(value);
  switch (member.field?.type) {
    case 'boolean':
      return value ? '✓' : '—';
    case 'dateTime':
      return new Date(String(value)).toLocaleString(language);
    case 'choice':
      return labelOf(member, String(value));
    case 'multiChoice':
      return Array.isArray(value) ? value.map((v) => labelOf(member, String(v))).join(', ') : String(value);
    case 'json':
      return JSON.stringify(value);
    default:
      return String(value);
  }
}

/**
 * Saves one choice of a record, from its cell or its card, at the version it was read: a change
 * made meanwhile is a conflict, not an overwrite. Settles once the lists are read again.
 */
export function useSetChoice(slug: string, table: string, member: Member) {
  const { t } = usePluginT();
  const api = usePluginApi();
  const qc = useQueryClient();
  return useMutation({
    mutationFn: ({ row, value }: { row: RecordRow; value: string | string[] | null }) =>
      api.patch(instancePath(slug, `/_records/${table}/${row.id}`), { [member.apiName]: value, version: row.version }),
    onError: (error) => {
      const fields = (error as { detail?: { fields?: Record<string, string> } }).detail?.fields;
      if (fields?.[member.apiName]) toast.error(fields[member.apiName]);
      else if ((error as { status?: number }).status === 409) toast.error(t('records.conflict'));
      else toastApiError(error, t);
    },
    onSettled: () => qc.invalidateQueries({ queryKey: [rootKey(slug), 'records'] }),
  });
}
