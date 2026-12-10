import { useState } from 'react';
import { Trash2, Upload } from 'lucide-react';
import { Button, Card, CardContent, Input, Label, LoadFailed, toastApiError } from '@dcms/ui';
import { useTranslation } from 'react-i18next';
import { date } from '../../lib/format';
import { can, useMe, Perm } from '../../lib/permissions';
import { useCatalog, useCatalogMutations } from './api';

/**
 * The platform's solution catalogue (ADR 0045 S6): packages a workspace exported, published here
 * for every workspace to install and upgrade from, and for new workspaces to start with.
 */
export function SolutionCatalog() {
  const { t } = useTranslation();
  const me = useMe(true);
  const catalog = useCatalog(can(me.data, Perm.TenantsRead));
  const m = useCatalogMutations();
  const [file, setFile] = useState<File | null>(null);
  if (!can(me.data, Perm.TenantsRead)) return null;
  const write = can(me.data, Perm.TenantsWrite);

  return (
    <section className="mt-10 space-y-3">
      <div>
        <h2 className="text-lg font-semibold">Solution catalogue</h2>
        <p className="text-sm text-muted-foreground">
          Solution packages every workspace can install and upgrade from, and a new workspace can start with.
        </p>
      </div>
      {catalog.isError ? <LoadFailed onRetry={() => void catalog.refetch()} /> : null}
      <Card>
        <CardContent className="divide-y p-0">
          {(catalog.data ?? []).length === 0 ? (
            <p className="p-4 text-sm text-muted-foreground">Nothing published yet.</p>
          ) : null}
          {(catalog.data ?? []).map((e) => (
            <div key={`${e.uniqueName}@${e.version}`} className="flex flex-wrap items-center gap-2 p-3 text-sm">
              <span className="font-medium">{e.displayName}</span>
              <code className="text-xs text-muted-foreground">{e.uniqueName}</code>
              <span>{e.version}</span>
              {e.publisher ? <span className="text-muted-foreground">by {e.publisher}</span> : null}
              <span className="flex-1" />
              <span className="text-xs text-muted-foreground">{date(e.publishedAt)}</span>
              {write ? (
                <Button size="icon" variant="ghost" aria-label={`Withdraw ${e.uniqueName} ${e.version}`} disabled={m.withdraw.isPending}
                  onClick={() => m.withdraw.mutate(e, { onError: (err) => toastApiError(err, t) })}>
                  <Trash2 aria-hidden />
                </Button>
              ) : null}
            </div>
          ))}
        </CardContent>
      </Card>
      {write ? (
        <form
          className="flex flex-col gap-2 sm:flex-row sm:items-end"
          onSubmit={(ev) => {
            ev.preventDefault();
            if (file) m.publish.mutate(file, { onSuccess: () => setFile(null), onError: (err) => toastApiError(err, t) });
          }}
        >
          <div className="flex flex-1 flex-col gap-1.5">
            <Label htmlFor="catalog-file">Publish a package</Label>
            <Input id="catalog-file" type="file" accept=".zip" onChange={(ev) => setFile(ev.target.files?.[0] ?? null)} />
          </div>
          <Button type="submit" disabled={!file || m.publish.isPending}>
            <Upload aria-hidden />
            Publish
          </Button>
        </form>
      ) : null}
    </section>
  );
}
