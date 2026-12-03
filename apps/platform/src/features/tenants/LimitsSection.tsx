import { useEffect, useMemo, useState } from 'react';
import { RotateCcw } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { Button, Input, Label, cn, toastApiError } from '@dcms/ui';
import { count } from '../../lib/format';
import { can, useMe, Perm } from '../../lib/permissions';
import { useSetTenantLimits, useTenantLimits, type TenantLimit } from './api';

const ok = (limit: TenantLimit, value: number | null) =>
  value === null || (Number.isInteger(value) && value >= limit.min && value <= limit.max);
const parse = (text: string | undefined) => (!text || text.trim() === '' ? null : Number(text));

/**
 * The tenant's limits (ADR 0042): every one the platform enforces, its default, and this tenant's
 * override. Empty is the default; only overrides are stored, and the whole set is saved at once.
 * Changes reach every service within a minute.
 */
export function LimitsSection({ tenantId }: { tenantId: string }) {
  const { t } = useTranslation();
  const me = useMe(true);
  const limits = useTenantLimits(tenantId);
  const save = useSetTenantLimits(tenantId);
  const mayChange = can(me.data, Perm.TenantsWrite);
  const [typed, setTyped] = useState<Record<string, string>>({});

  // Start from what is stored, and again after every save.
  useEffect(() => {
    if (limits.data) setTyped(Object.fromEntries(limits.data.map((l) => [l.key, l.value?.toString() ?? ''])));
  }, [limits.data]);

  const groups = useMemo(() => {
    const all = new Map<string, TenantLimit[]>();
    for (const l of limits.data ?? []) all.set(l.group, [...(all.get(l.group) ?? []), l]);
    return [...all];
  }, [limits.data]);

  if (limits.isLoading) return <p className="text-sm text-muted-foreground">Loading…</p>;
  if (!limits.data) return <p className="text-sm text-muted-foreground">The limits could not be loaded.</p>;

  const values = Object.fromEntries(limits.data.map((l) => [l.key, parse(typed[l.key])]));
  const valid = limits.data.every((l) => ok(l, values[l.key]));
  const dirty = limits.data.some((l) => values[l.key] !== l.value);
  const submit = () =>
    save.mutate(values, { onSuccess: () => toast.success('Limits saved; every service has them within a minute'), onError: (e) => toastApiError(e, t) });

  return (
    <section className="mb-8">
      <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
        <div className="min-w-0">
          <h2 className="text-base font-semibold">Limits</h2>
          <p className="text-xs text-muted-foreground">Whole workspace. Empty is the platform default.</p>
        </div>
        {mayChange && (
          <Button size="sm" disabled={!dirty || !valid || save.isPending} onClick={submit}>
            Save limits
          </Button>
        )}
      </div>
      {groups.map(([group, rows]) => (
        <div key={group} className="mb-5">
          <h3 className="mb-2 text-xs font-medium uppercase tracking-wide text-muted-foreground">{group}</h3>
          <div className="grid grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-3">
            {rows.map((l) => {
              const value = values[l.key];
              const effective = value ?? l.default;
              const id = `limit-${l.key}`;
              return (
                <div key={l.key} className="space-y-1.5">
                  <div className="flex items-center justify-between gap-2">
                    <Label htmlFor={id}>{l.title}</Label>
                    {mayChange && value !== null && (
                      <button
                        type="button"
                        className="inline-flex items-center gap-1 text-xs text-muted-foreground hover:text-foreground"
                        aria-label={`Reset ${l.title} to the default`}
                        onClick={() => setTyped((all) => ({ ...all, [l.key]: '' }))}
                      >
                        <RotateCcw className="h-3 w-3" aria-hidden />
                        Default
                      </button>
                    )}
                  </div>
                  <Input
                    id={id}
                    type="number"
                    inputMode="numeric"
                    min={l.min}
                    max={l.max}
                    placeholder={l.default === null ? 'No limit (default)' : `${count(l.default)} (default)`}
                    value={typed[l.key] ?? ''}
                    disabled={!mayChange}
                    aria-invalid={!ok(l, value)}
                    onChange={(e) => setTyped((all) => ({ ...all, [l.key]: e.target.value }))}
                  />
                  <p className={cn('text-xs', ok(l, value) ? 'text-muted-foreground' : 'text-destructive')}>
                    {l.used !== null && (
                      <span className="font-medium text-foreground">
                        {count(l.used)} used{effective !== null ? ` of ${count(effective)}` : ''}.{' '}
                      </span>
                    )}
                    {l.description} {count(l.min)}–{count(l.max)} {l.unit}.
                  </p>
                </div>
              );
            })}
          </div>
        </div>
      ))}
    </section>
  );
}
