import { useEffect, useMemo, useState } from 'react';
import { RotateCcw } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import {
  Button, CenteredSpinner, EmptyState, Input, Label, Select, SelectContent, SelectItem, SelectTrigger, SelectValue,
  Textarea, cn, toastApiError,
} from '@dcms/ui';
import { since } from '../../lib/format';
import { usePlatformSettings, useSetPlatformSettings, type PlatformSetting, type SettingValue } from './api';

/** A setting as typed: text for the inputs, null for "the default". */
type Draft = Record<string, string | null>;
const DEFAULT = '__default';

const show = (s: PlatformSetting, v: SettingValue) =>
  s.kind === 'bool' ? (v ? 'On' : 'Off') : s.kind === 'list' ? ((v as string[]).join(', ') || 'none') : String(v);

const toText = (s: PlatformSetting, v: SettingValue | null): string | null =>
  v === null ? null : s.kind === 'list' ? (v as string[]).join('\n') : String(v);

function parse(s: PlatformSetting, text: string | null): SettingValue | null {
  if (text === null || (s.kind !== 'bool' && text.trim() === '')) return null;
  switch (s.kind) {
    case 'int': return Number(text);
    case 'bool': return text === 'true';
    case 'list': return text.split('\n').map((l) => l.trim()).filter(Boolean);
    default: return text;
  }
}

function problem(s: PlatformSetting, v: SettingValue | null): string | null {
  if (v === null) return null;
  if (s.kind === 'int') {
    const n = v as number;
    if (!Number.isInteger(n)) return 'A whole number.';
    if ((s.min !== null && n < s.min) || (s.max !== null && n > s.max)) return `Between ${s.min} and ${s.max}.`;
  }
  if (s.kind === 'list' && s.options && (v as string[]).some((e) => !s.options!.includes(e))) {
    return `Only: ${s.options.join(', ')}.`;
  }
  return null;
}

/**
 * The platform's own settings (ADR 0043): who may join, security policy, features, retention,
 * maintenance. Each shows the platform default; only changes from it are stored. A save reaches
 * every service at once, and any that missed the message within a minute.
 */
export function SettingsPage() {
  const { t } = useTranslation();
  const settings = usePlatformSettings();
  const save = useSetPlatformSettings();
  const [draft, setDraft] = useState<Draft>({});

  useEffect(() => {
    if (settings.data) setDraft(Object.fromEntries(settings.data.map((s) => [s.key, toText(s, s.value)])));
  }, [settings.data]);

  const groups = useMemo(() => {
    const all = new Map<string, PlatformSetting[]>();
    for (const s of settings.data ?? []) all.set(s.group, [...(all.get(s.group) ?? []), s]);
    return [...all];
  }, [settings.data]);

  if (settings.isLoading) return <CenteredSpinner />;
  const rows = settings.data ?? [];
  const values = Object.fromEntries(rows.map((s) => [s.key, parse(s, draft[s.key] ?? null)]));
  const changed = rows.filter((s) => JSON.stringify(values[s.key]) !== JSON.stringify(s.value));
  const valid = rows.every((s) => problem(s, values[s.key]) === null);

  const submit = () =>
    save.mutate(Object.fromEntries(changed.map((s) => [s.key, values[s.key]])), {
      onSuccess: () => toast.success('Settings saved; every service has them within a minute'),
      onError: (e) => toastApiError(e, t),
    });

  return (
    <div className="mx-auto w-full max-w-4xl px-4 py-8 sm:px-6">
      <header className="mb-6 flex flex-wrap items-start justify-between gap-4">
        <div className="min-w-0 flex-[1_1_20rem]">
          <h1 className="text-2xl font-semibold tracking-tight">Settings</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            The whole platform’s. Each one shows its default; only changes from it are kept.
          </p>
        </div>
        <Button disabled={changed.length === 0 || !valid || save.isPending} onClick={submit}>
          Save{changed.length > 0 ? ` (${changed.length})` : ''}
        </Button>
      </header>

      {rows.length === 0 && <EmptyState title="No settings" description="This platform has no settings to change yet." />}
      {groups.map(([group, members]) => (
        <section key={group} className="mb-8">
          <h2 className="mb-3 text-base font-semibold">{group}</h2>
          <div className="divide-y rounded-md border">
            {members.map((s) => (
              <SettingRow
                key={s.key}
                setting={s}
                text={draft[s.key] ?? null}
                problem={problem(s, values[s.key])}
                onChange={(text) => setDraft((all) => ({ ...all, [s.key]: text }))}
              />
            ))}
          </div>
        </section>
      ))}
    </div>
  );
}

function SettingRow({
  setting: s, text, problem, onChange,
}: {
  setting: PlatformSetting;
  text: string | null;
  problem: string | null;
  onChange: (text: string | null) => void;
}) {
  const id = `setting-${s.key}`;
  const control = (() => {
    switch (s.kind) {
      case 'bool':
      case 'enum': {
        const choices = s.kind === 'bool' ? [['true', 'On'], ['false', 'Off']] : (s.options ?? []).map((o) => [o, o]);
        return (
          <Select value={text ?? DEFAULT} onValueChange={(v) => onChange(v === DEFAULT ? null : v)}>
            <SelectTrigger id={id} className="w-full sm:w-64"><SelectValue /></SelectTrigger>
            <SelectContent>
              <SelectItem value={DEFAULT}>Default ({show(s, s.default)})</SelectItem>
              {choices.map(([value, label]) => <SelectItem key={value} value={value}>{label}</SelectItem>)}
            </SelectContent>
          </Select>
        );
      }
      case 'text':
      case 'list':
        return (
          <Textarea
            id={id}
            rows={s.kind === 'list' ? 3 : 2}
            placeholder={`${show(s, s.default)} (default)${s.kind === 'list' ? ' — one per line' : ''}`}
            value={text ?? ''}
            aria-invalid={!!problem}
            onChange={(e) => onChange(e.target.value === '' ? null : e.target.value)}
          />
        );
      default:
        return (
          <Input
            id={id}
            type="number"
            inputMode="numeric"
            className="w-full sm:w-48"
            min={s.min ?? undefined}
            max={s.max ?? undefined}
            placeholder={`${show(s, s.default)} (default)`}
            value={text ?? ''}
            aria-invalid={!!problem}
            onChange={(e) => onChange(e.target.value === '' ? null : e.target.value)}
          />
        );
    }
  })();

  return (
    <div className="space-y-1.5 p-4">
      <div className="flex items-center justify-between gap-2">
        <Label htmlFor={id}>{s.title}</Label>
        {text !== null && (
          <button
            type="button"
            className="inline-flex items-center gap-1 text-xs text-muted-foreground hover:text-foreground"
            aria-label={`Reset ${s.title} to the default`}
            onClick={() => onChange(null)}
          >
            <RotateCcw className="h-3 w-3" aria-hidden />
            Default
          </button>
        )}
      </div>
      {control}
      <p className={cn('text-xs', problem ? 'text-destructive' : 'text-muted-foreground')}>
        {problem ?? s.description}
        {s.updatedAt && !problem && ` Changed ${since(s.updatedAt)}${s.updatedBy ? ` by ${s.updatedBy}` : ''}.`}
      </p>
    </div>
  );
}

export default SettingsPage;
