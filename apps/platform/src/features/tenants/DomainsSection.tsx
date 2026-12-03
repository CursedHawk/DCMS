import { useState } from 'react';
import { ChevronDown, ChevronRight, RefreshCw, Search } from 'lucide-react';
import { Button, EmptyState, cn, toastApiError } from '@dcms/ui';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { date, since } from '../../lib/format';
import { can, useMe, Perm } from '../../lib/permissions';
import {
  useDnsCheck, useReissueCertificate, useTenantDomains,
  type DnsCheck, type NotServing, type TenantDomain, type TenantEnvironment,
} from './api';

const WHY: Record<NotServing, string> = {
  unverified: 'Waiting for DNS verification',
  unlinked: 'Not linked to a site',
  'site-deleted': 'Its site was deleted',
  unpublished: 'Its site has nothing published',
  suspended: 'The workspace is suspended',
};

type Tone = 'success' | 'warning' | 'destructive';

/** One status per domain, the one that matters most: a failing certificate beats a quiet "serving". */
function status(d: TenantDomain): { label: string; tone: Tone } {
  if (d.certificate.state !== 'wildcard' && d.certificate.failures > 0) return { label: 'Certificate failing', tone: 'destructive' };
  if (d.notServing === 'unverified') return { label: 'Pending DNS', tone: 'warning' };
  if (d.notServing) return { label: `Not serving: ${WHY[d.notServing].toLowerCase()}`, tone: 'warning' };
  return { label: 'Serving', tone: 'success' };
}

/**
 * A tenant's domains, the whole picture (#696): which environment and site each serves, why it
 * does not when it does not (the delivery plane's own conditions), the TXT record a pending one
 * needs, its certificate or the platform wildcard that covers it, and DNS as it answers now.
 */
export function DomainsSection({ tenantId, environment }: { tenantId: string; environment: TenantEnvironment }) {
  const [everywhere, setEverywhere] = useState(false);
  const domains = useTenantDomains(tenantId, everywhere ? undefined : environment.id);
  const groups = new Map<string, TenantDomain[]>();
  for (const d of domains.data ?? []) groups.set(d.environment.name, [...(groups.get(d.environment.name) ?? []), d]);

  return (
    <section className="mb-8">
      <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
        <div className="min-w-0">
          <h2 className="text-base font-semibold">Domains</h2>
          <p className="text-xs text-muted-foreground">{everywhere ? 'Every environment' : `In ${environment.name}`}</p>
        </div>
        <div role="group" aria-label="Which domains" className="inline-flex rounded-md border p-0.5 text-xs">
          {[false, true].map((all) => (
            <button
              key={String(all)}
              type="button"
              aria-pressed={everywhere === all}
              onClick={() => setEverywhere(all)}
              className={cn('rounded-sm px-2 py-1', everywhere === all ? 'bg-accent text-foreground' : 'text-muted-foreground')}
            >
              {all ? 'All environments' : environment.name}
            </button>
          ))}
        </div>
      </div>

      {domains.isLoading ? (
        <p className="text-sm text-muted-foreground">Loading…</p>
      ) : groups.size === 0 ? (
        <EmptyState title="No domains" description={everywhere ? 'The workspace has no domains.' : `No domains in ${environment.name}.`} />
      ) : (
        [...groups].map(([name, rows]) => (
          <div key={name} className="mb-4">
            {everywhere && <h3 className="mb-1.5 text-xs font-medium uppercase tracking-wide text-muted-foreground">{name}</h3>}
            <ul className="divide-y rounded-md border">
              {rows.map((d) => <DomainRow key={d.id} tenantId={tenantId} domain={d} />)}
            </ul>
          </div>
        ))
      )}
    </section>
  );
}

function DomainRow({ tenantId, domain: d }: { tenantId: string; domain: TenantDomain }) {
  const [open, setOpen] = useState(false);
  const s = status(d);
  const serves = d.site
    ? `Serves ${d.site.name ?? 'a deleted site'}${d.branch ? ` (branch ${d.branch})` : ''}`
    : 'Not linked to a site';

  return (
    <li className="text-sm">
      <button
        type="button"
        aria-expanded={open}
        onClick={() => setOpen(!open)}
        className="grid w-full grid-cols-[auto_1fr] items-start gap-x-2 px-3 py-2 text-left hover:bg-accent/50 sm:grid-cols-[auto_1fr_auto]"
      >
        {open ? <ChevronDown className="mt-0.5 h-4 w-4" aria-hidden /> : <ChevronRight className="mt-0.5 h-4 w-4" aria-hidden />}
        <span className="min-w-0">
          <span className="font-mono [overflow-wrap:anywhere]">{d.hostname}</span>
          <span className="mt-0.5 block text-xs text-muted-foreground">
            {[d.kind === 'provided' ? 'Provided address' : 'Own domain', d.primary && 'primary', serves, certificateLine(d)]
              .filter(Boolean)
              .join(' · ')}
          </span>
        </span>
        <Chip tone={s.tone} className="col-start-2 mt-1 justify-self-start sm:col-start-auto sm:mt-0">{s.label}</Chip>
      </button>
      {open && <DomainDetails tenantId={tenantId} domain={d} />}
    </li>
  );
}

function certificateLine(d: TenantDomain): string {
  const c = d.certificate;
  if (c.state === 'wildcard') return `covered by ${c.coveredBy}`;
  if (c.state === 'own') return `certificate until ${date(c.notAfter)}`;
  return c.failures > 0 ? 'certificate failing' : 'no certificate yet';
}

function DomainDetails({ tenantId, domain: d }: { tenantId: string; domain: TenantDomain }) {
  const { t } = useTranslation();
  const me = useMe(true);
  const check = useDnsCheck(tenantId);
  const reissue = useReissueCertificate(tenantId);
  const c = d.certificate;
  // Not for a name the platform wildcard serves, nor one whose owner uploaded their own.
  const mayReissue = can(me.data, Perm.CertificatesManage) && d.verifiedAt && c.state !== 'wildcard' && c.source !== 'Custom';

  return (
    <div className="space-y-3 border-t bg-muted/30 px-3 py-3 text-xs sm:pl-9">
      <dl className="grid grid-cols-1 gap-x-6 gap-y-2 sm:grid-cols-2">
        <Item label="Environment">{d.environment.name}</Item>
        <Item label="Added">{date(d.createdAt)}{d.verifiedAt ? `, verified ${date(d.verifiedAt)}` : ', not verified'}</Item>
        {d.txt && (
          <Item label="TXT record the tenant must publish" wide>
            <code className="block [overflow-wrap:anywhere]">{d.txt.name}</code>
            <code className="block [overflow-wrap:anywhere]">{d.txt.value}</code>
          </Item>
        )}
        <Item label="Certificate" wide>
          {c.state === 'wildcard' && <>Served by the platform certificate for <code>{c.coveredBy}</code>.</>}
          {c.state === 'own' && <>{c.source === 'Custom' ? 'Uploaded by the tenant' : c.issuer}, valid until {date(c.notAfter)}.</>}
          {c.state === 'none' && 'None yet: one is issued once the domain is verified and linked to a site.'}
          {c.lastError && <span className="mt-1 block text-destructive [overflow-wrap:anywhere]">Last attempt failed ({c.failures}×): {c.lastError}</span>}
          {c.reissueRequested && <span className="mt-1 block text-muted-foreground">A new certificate has been asked for.</span>}
        </Item>
      </dl>

      <div className="flex flex-wrap gap-2">
        <Button variant="outline" size="sm" disabled={check.isPending} onClick={() => check.mutate(d.id, { onError: (e) => toastApiError(e, t) })}>
          <Search aria-hidden />
          Check DNS now
        </Button>
        {mayReissue && (
          <Button
            variant="outline"
            size="sm"
            disabled={reissue.isPending}
            onClick={() =>
              reissue.mutate(d.id, {
                onSuccess: () => toast.success(`A new certificate is on its way for ${d.hostname}`),
                onError: (e) => toastApiError(e, t),
              })
            }
          >
            <RefreshCw aria-hidden />
            Reissue certificate
          </Button>
        )}
      </div>
      {check.data && <DnsAnswer answer={check.data} />}
    </div>
  );
}

function DnsAnswer({ answer: a }: { answer: DnsCheck }) {
  if (a.error) return <p className="text-destructive">DNS did not answer: {a.error}</p>;
  return (
    <dl aria-label="DNS answer" className="grid grid-cols-1 gap-x-6 gap-y-2 rounded-md border bg-background p-3 sm:grid-cols-2">
      <Item label={`Asked ${since(a.checkedAt)}`} wide>
        {a.pointsHere ? (
          <Chip tone="success">Points at this platform</Chip>
        ) : (
          <Chip tone="warning">{a.addresses?.length ? 'Points somewhere else' : 'Resolves to nothing'}</Chip>
        )}
      </Item>
      <Item label="Addresses">{a.addresses?.join(', ') || 'none'}</Item>
      <Item label="Platform addresses">{a.platformAddresses?.join(', ') || 'unknown'}</Item>
      {a.cnames && a.cnames.length > 0 && <Item label="CNAME" wide>{a.cnames.join(' → ')}</Item>}
      {a.txt && (
        <Item label="Verification TXT" wide>
          {a.txt.matches ? 'Present and correct' : a.txt.found.length ? `Found, but not the token (${a.txt.found.join(', ')})` : 'Not found'}
        </Item>
      )}
    </dl>
  );
}

function Item({ label, wide, children }: { label: string; wide?: boolean; children: React.ReactNode }) {
  return (
    <div className={cn('min-w-0', wide && 'sm:col-span-2')}>
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="[overflow-wrap:anywhere]">{children}</dd>
    </div>
  );
}

function Chip({ tone, className, children }: { tone: Tone; className?: string; children: React.ReactNode }) {
  const dot = { success: 'bg-[hsl(var(--success))]', warning: 'bg-[hsl(var(--warning))]', destructive: 'bg-destructive' }[tone];
  return (
    <span className={cn('inline-flex items-center gap-1.5 rounded-full border px-2 py-0.5 text-xs', className)}>
      <span aria-hidden className={cn('h-1.5 w-1.5 shrink-0 rounded-full', dot)} />
      {children}
    </span>
  );
}
