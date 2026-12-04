import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { Button, toastApiError } from '@dcms/ui';
import { can, useMe, Perm } from '../../lib/permissions';
import { useSetTenantFeatures, useTenantFeatures, type TenantFeature } from './api';

type Value = boolean | string[];

const describe = (f: TenantFeature, v: Value) =>
  typeof v === 'boolean'
    ? (v ? 'Yes' : 'No')
    : v.length === 0
      ? 'None'
      : v.map((x) => f.choices?.find((c) => c.value === x)?.label ?? x).join(', ');

/**
 * What this workspace may use (ADR 0043): each feature follows the platform's default unless set
 * here. A plugin taken away stops working at once, with its data kept, and works again once allowed.
 */
export function FeaturesSection({ tenantId }: { tenantId: string }) {
  const { t } = useTranslation();
  const me = useMe(true);
  const features = useTenantFeatures(tenantId);
  const save = useSetTenantFeatures(tenantId);
  const mayChange = can(me.data, Perm.TenantsWrite);
  const [draft, setDraft] = useState<Record<string, Value | null>>({});

  useEffect(() => {
    if (features.data) setDraft(Object.fromEntries(features.data.map((f) => [f.key, f.value])));
  }, [features.data]);

  if (features.isLoading) return <p className="text-sm text-muted-foreground">Loading…</p>;
  if (!features.data) return <p className="text-sm text-muted-foreground">The features could not be loaded.</p>;
  const dirty = features.data.some((f) => JSON.stringify(draft[f.key] ?? null) !== JSON.stringify(f.value));

  const submit = () => {
    const overrides = Object.fromEntries(Object.entries(draft).filter((e): e is [string, Value] => e[1] !== null));
    save.mutate(overrides, {
      onSuccess: (r) =>
        toast.success(
          r.appsSwitchedOff + r.appsSwitchedOn > 0
            ? `Saved: ${r.appsSwitchedOff} app(s) switched off, ${r.appsSwitchedOn} back on`
            : 'Saved',
        ),
      onError: (e) => toastApiError(e, t),
    });
  };

  return (
    <section className="mb-8">
      <div className="mb-3 flex flex-wrap items-start justify-between gap-2">
        <div className="min-w-0">
          <h2 className="text-base font-semibold">Features</h2>
          <p className="text-xs text-muted-foreground">What this workspace may use. Unset follows the platform’s settings.</p>
        </div>
        {mayChange && <Button size="sm" disabled={!dirty || save.isPending} onClick={submit}>Save features</Button>}
      </div>
      <ul className="divide-y rounded-md border">
        {features.data.map((f) => {
          const value = draft[f.key] ?? null;
          const own = value !== null;
          const shown = value ?? f.default;
          return (
            <li key={f.key} className="space-y-2 p-4 text-sm">
              <div className="flex flex-wrap items-start justify-between gap-2">
                <div className="min-w-0">
                  <p className="font-medium">{f.title}</p>
                  <p className="text-xs text-muted-foreground">{f.description}</p>
                </div>
                <label className="flex items-center gap-2 text-xs">
                  <input
                    type="checkbox"
                    disabled={!mayChange}
                    checked={!own}
                    aria-label={`${f.title}: follow the platform`}
                    onChange={(e) => setDraft((d) => ({ ...d, [f.key]: e.target.checked ? null : f.default }))}
                    className="h-3.5 w-3.5 accent-[hsl(var(--primary))]"
                  />
                  Follow the platform ({describe(f, f.default)})
                </label>
              </div>
              {own && f.kind === 'bool' && (
                <label className="flex items-center gap-2">
                  <input
                    type="checkbox"
                    disabled={!mayChange}
                    checked={shown as boolean}
                    aria-label={f.title}
                    onChange={(e) => setDraft((d) => ({ ...d, [f.key]: e.target.checked }))}
                    className="h-3.5 w-3.5 accent-[hsl(var(--primary))]"
                  />
                  Allowed
                </label>
              )}
              {own && f.kind === 'list' && (
                <ul className="grid grid-cols-1 gap-1 sm:grid-cols-2" aria-label={f.title}>
                  {(f.choices ?? []).map((c) => (
                    <li key={c.value}>
                      <label className="flex items-center gap-2">
                        <input
                          type="checkbox"
                          disabled={!mayChange}
                          checked={(shown as string[]).includes(c.value)}
                          onChange={(e) =>
                            setDraft((d) => {
                              const list = (d[f.key] as string[] | null) ?? [];
                              return { ...d, [f.key]: e.target.checked ? [...list, c.value] : list.filter((x) => x !== c.value) };
                            })
                          }
                          className="h-3.5 w-3.5 accent-[hsl(var(--primary))]"
                        />
                        <span className="[overflow-wrap:anywhere]">{c.label}</span>
                      </label>
                    </li>
                  ))}
                </ul>
              )}
            </li>
          );
        })}
      </ul>
    </section>
  );
}
