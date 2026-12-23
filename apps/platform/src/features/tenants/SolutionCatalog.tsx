import { useEffect, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Send, Trash2, Upload } from 'lucide-react';
import {
  Button,
  Card,
  CardContent,
  Input,
  Label,
  LoadFailed,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  toastApiError,
} from '@dcms/ui';
import { useJob } from '../jobs/api';
import { useTranslation } from 'react-i18next';
import { date } from '../../lib/format';
import { can, useMe, Perm } from '../../lib/permissions';
import { useCatalog, useCatalogMutations, useTenants, useWorkspaceVersions } from './api';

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
                  <Trash2 className="h-4 w-4" aria-hidden />
                </Button>
              ) : null}
              {e.notes ? <p className="basis-full whitespace-pre-wrap text-xs text-muted-foreground">{e.notes}</p> : null}
            </div>
          ))}
        </CardContent>
      </Card>
      {write ? <FromWorkspace /> : null}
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
            <Upload className="h-4 w-4" aria-hidden />
            Publish
          </Button>
        </form>
      ) : null}
    </section>
  );
}

/**
 * Publishes a version a workspace already keeps (part 2): pick the workspace, then one of its
 * versions; the platform copies that very package into the catalogue, as a job.
 */
function FromWorkspace() {
  const { t } = useTranslation();
  const qc = useQueryClient();
  const m = useCatalogMutations();
  const tenants = useTenants('');
  const [tenantId, setTenantId] = useState<string | null>(null);
  const versions = useWorkspaceVersions(tenantId);
  const [picked, setPicked] = useState('');
  const [jobId, setJobId] = useState<string | undefined>();
  const job = useJob(jobId);
  const status = job.data?.job.status;
  useEffect(() => {
    if (status === 'Succeeded') void qc.invalidateQueries({ queryKey: ['platform-solutions'] });
  }, [status, qc]);
  const chosen = versions.data?.find((v) => `${v.solutionId}@${v.version}` === picked);
  return (
    <form
      aria-labelledby="catalog-from-workspace"
      className="flex flex-col gap-2 rounded-md border p-3"
      onSubmit={(ev) => {
        ev.preventDefault();
        if (!tenantId || !chosen) return;
        m.fromWorkspace.mutate(
          { tenantId, solution: chosen.solutionId, version: chosen.version },
          { onSuccess: (r) => setJobId(r.jobId), onError: (err) => toastApiError(err, t) },
        );
      }}
    >
      <Label id="catalog-from-workspace">Publish a workspace’s version</Label>
      <div className="flex flex-col gap-2 sm:flex-row">
        <Select value={tenantId ?? ''} onValueChange={(v) => (setTenantId(v), setPicked(''))}>
          <SelectTrigger className="sm:w-56" aria-label="Workspace">
            <SelectValue placeholder="Workspace" />
          </SelectTrigger>
          <SelectContent>
            {(tenants.data ?? []).map((w) => (
              <SelectItem key={w.tenantId} value={w.tenantId}>
                {w.name ?? w.slug}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
        <Select value={picked} onValueChange={setPicked} disabled={!tenantId}>
          <SelectTrigger className="sm:flex-1" aria-label="Version">
            <SelectValue placeholder={tenantId && versions.data?.length === 0 ? 'No versions kept' : 'Version'} />
          </SelectTrigger>
          <SelectContent>
            {(versions.data ?? []).map((v) => (
              <SelectItem key={`${v.solutionId}@${v.version}`} value={`${v.solutionId}@${v.version}`}>
                {v.displayName} {v.version}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
        <Button type="submit" disabled={!chosen || m.fromWorkspace.isPending || status === 'Running' || status === 'Queued'}>
          <Send className="h-4 w-4" aria-hidden />
          Publish
        </Button>
      </div>
      {chosen?.notes ? <p className="whitespace-pre-wrap text-xs text-muted-foreground">{chosen.notes}</p> : null}
      {status ? (
        <p className="text-xs text-muted-foreground" role="status">
          {status === 'Succeeded' ? 'Published.' : status === 'Failed' ? `Not published: ${job.data?.job.errorDetail ?? 'see Jobs'}` : 'Publishing…'}
        </p>
      ) : null}
    </form>
  );
}
