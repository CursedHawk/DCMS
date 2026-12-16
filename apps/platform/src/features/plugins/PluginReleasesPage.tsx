import { useState } from 'react';
import { RotateCcw } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { Button, CenteredSpinner, EmptyState, Input, toastApiError } from '@dcms/ui';
import { usePluginReleases, useSetSupportEnd, type PluginRelease } from './api';

/**
 * Plugin versions (ADR 0047): each released version and when it stops being supported. Apps on
 * an older major are updated for them then, or switched off when that cannot be done; moving the
 * date here gives tenants more time, or less.
 */
export function PluginReleasesPage() {
  const releases = usePluginReleases();
  if (releases.isLoading) return <CenteredSpinner />;
  const rows = releases.data ?? [];
  const plugins = [...new Set(rows.map((r) => r.pluginId))];

  return (
    <div className="mx-auto w-full max-w-4xl px-4 sm:px-6 py-8">
      <header className="mb-6">
        <h1 className="text-2xl font-semibold tracking-tight">Plugin versions</h1>
        <p className="mt-1 text-sm text-muted-foreground">
          Every plugin version this platform has run. When an older major's support ends, its apps
          are updated to the current version, or switched off with their data kept if that cannot be
          done. Tenants are told 30, 7 and 1 days before.
        </p>
      </header>
      {plugins.length === 0 ? (
        <EmptyState
          title="No releases yet"
          description="They are recorded within an hour of a deploy."
        />
      ) : (
        plugins.map((id) => (
          <section key={id} className="mb-8 border-t border-border pt-5">
            <h2 className="mb-3 text-sm font-medium text-foreground">{id}</h2>
            <ul className="space-y-2">
              {rows
                .filter((r) => r.pluginId === id)
                .map((r) => (
                  <ReleaseRow key={r.version} release={r} />
                ))}
            </ul>
          </section>
        ))
      )}
    </div>
  );
}

function day(iso: string | null) {
  return iso ? new Date(iso).toLocaleDateString() : null;
}

function ReleaseRow({ release: r }: { release: PluginRelease }) {
  const { t } = useTranslation();
  const set = useSetSupportEnd();
  const ends = r.supportEndsOverride ?? r.supportEndsAt;
  const [date, setDate] = useState(ends ? ends.slice(0, 10) : '');

  const save = (endsAt: string | null) =>
    set.mutate(
      { pluginId: r.pluginId, version: r.version, endsAt },
      {
        onSuccess: () => toast.success(endsAt ? 'Support date saved.' : 'Support date reset.'),
        onError: (e) => toastApiError(e, t),
      },
    );

  return (
    <li className="flex flex-col gap-2 rounded-md border border-border bg-card p-3 sm:flex-row sm:items-center">
      <div className="min-w-0 flex-1">
        <div className="font-medium">
          {r.version} <span className="text-xs font-normal text-muted-foreground">{r.source}</span>
        </div>
        <div className="text-xs text-muted-foreground">
          Released {day(r.publishedAt)}
          {ends ? ` · supported until ${day(ends)}` : ' · supported'}
          {r.supportEndsOverride ? ` (set by ${r.overriddenBy ?? 'an operator'})` : ''}
        </div>
      </div>
      <div className="flex items-center gap-2">
        <label className="sr-only" htmlFor={`ends-${r.pluginId}-${r.version}`}>
          Support ends for {r.pluginId} {r.version}
        </label>
        <Input
          id={`ends-${r.pluginId}-${r.version}`}
          type="date"
          className="w-40"
          value={date}
          onChange={(e) => setDate(e.target.value)}
        />
        <Button
          size="sm"
          disabled={!date || set.isPending}
          onClick={() => save(new Date(`${date}T00:00:00Z`).toISOString())}
        >
          Save
        </Button>
        {r.supportEndsOverride ? (
          <Button
            size="sm"
            variant="ghost"
            aria-label="Reset to the release's own date"
            disabled={set.isPending}
            onClick={() => save(null)}
          >
            <RotateCcw className="h-4 w-4" aria-hidden />
          </Button>
        ) : null}
      </div>
    </li>
  );
}
