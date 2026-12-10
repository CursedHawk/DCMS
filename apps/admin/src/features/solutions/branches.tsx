import { Check, ExternalLink, GitBranch } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import { Badge, Button, Card, CardContent, CenteredSpinner, LoadFailed, SectionHeader, toastApiError } from '@dcms/ui';
import {
  useConfigBranches,
  useDeployRequestMutations,
  useDeployRequests,
  type Environment,
} from '../environments/api';

const short = (sha: string | null | undefined) => sha?.slice(0, 12) ?? '';

/*
 * A solution's git, as one environment sees it (ADR 0044 GC4.3, ADR 0045 part 2): the branches of
 * its repository with their checks, and the deploy requests waiting on approvals there. Every call
 * goes to the solution `SolutionScope` names.
 */

export function Branches({ env }: { env: Environment }) {
  const { t } = useTranslation();
  const branches = useConfigBranches(env.name);
  const { request } = useDeployRequestMutations(env.name);
  if (branches.isLoading) return <CenteredSpinner />;
  if (branches.isError) return <LoadFailed onRetry={() => void branches.refetch()} />;
  return (
    <section className="flex flex-col gap-3">
      <SectionHeader title={t('environments.git.branchesTitle')} description={t('environments.git.branchesHint')} />
      <Card>
        <CardContent className="divide-y p-0">
          {(branches.data ?? []).map((b) => (
            <div key={b.name} className="flex flex-wrap items-center gap-2 p-3 text-sm">
              <GitBranch className="h-4 w-4 text-muted-foreground" aria-hidden />
              <span className="font-mono text-xs [overflow-wrap:anywhere]">{b.name}</span>
              <span className="font-mono text-xs text-muted-foreground">{short(b.head)}</span>
              {b.environment ? <Badge tone="outline">{b.environment}</Badge> : null}
              {b.check ? <Badge tone={b.check === 'success' ? 'success' : 'outline'}>{t('environments.git.check', { state: b.check })}</Badge> : null}
              {b.autoDeploys ? <Badge>{t('environments.git.autoDeploys')}</Badge> : b.deploysHere ? <Badge tone="outline">{t('environments.git.deploysHere')}</Badge> : null}
              <span className="flex-1" />
              {b.deploysHere && !b.environment ? (
                <Button
                  variant="outline"
                  size="sm"
                  disabled={request.isPending}
                  onClick={() =>
                    request.mutate(b.name, {
                      onSuccess: (r) => toast.success(t('environments.git.requested', { number: r.number })),
                      onError: (err) => toastApiError(err, t),
                    })
                  }
                >
                  {t('environments.git.requestDeploy')}
                </Button>
              ) : null}
            </div>
          ))}
        </CardContent>
      </Card>
    </section>
  );
}

export function Requests({ env }: { env: Environment }) {
  const { t } = useTranslation();
  const requests = useDeployRequests(env.name);
  const { approve } = useDeployRequestMutations(env.name);
  if (requests.isLoading) return <CenteredSpinner />;
  if (requests.isError) return <LoadFailed onRetry={() => void requests.refetch()} />;
  const list = requests.data ?? [];
  return (
    <section className="flex flex-col gap-3">
      <SectionHeader title={t('environments.git.requestsTitle')} description={t('environments.git.requestsHint')} />
      {list.length === 0 ? (
        <p className="text-sm text-muted-foreground">{t('environments.git.noRequests')}</p>
      ) : (
        <Card>
          <CardContent className="divide-y p-0">
            {list.map((r) => (
              <div key={r.number} className="flex flex-wrap items-center gap-2 p-3 text-sm">
                <span className="font-medium">#{r.number}</span>
                <span className="min-w-0 basis-full [overflow-wrap:anywhere] sm:basis-0 sm:flex-1">{r.title}</span>
                <span className="font-mono text-xs text-muted-foreground">
                  {r.from} {short(r.head)}
                </span>
                <Badge tone={r.approvals >= r.required ? 'success' : 'outline'}>
                  {t('environments.git.approvals', { count: r.approvals, required: r.required })}
                </Badge>
                {r.url ? (
                  <a
                    href={r.url}
                    target="_blank"
                    rel="noreferrer"
                    className="inline-flex h-9 w-9 items-center justify-center rounded-md hover:bg-accent"
                    aria-label={t('environments.git.open', { number: r.number })}
                  >
                    <ExternalLink className="h-4 w-4" />
                  </a>
                ) : null}
                <Button
                  variant="outline"
                  size="sm"
                  disabled={approve.isPending}
                  onClick={() => approve.mutate(r.number, { onError: (err) => toastApiError(err, t) })}
                >
                  <Check className="h-4 w-4" /> {t('environments.git.approve')}
                </Button>
              </div>
            ))}
          </CardContent>
        </Card>
      )}
    </section>
  );
}

