import { Check, ExternalLink, GitBranch, Plus, Trash2 } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import {
  Badge,
  Button,
  Card,
  CardContent,
  CenteredSpinner,
  Input,
  LoadFailed,
  SectionHeader,
  toastApiError,
} from '@dcms/ui';
import {
  useConfigBranches,
  useDeployRequestMutations,
  useDeployRequests,
  useGitSettingMutations,
  useGitSettings,
  useMirrorMutations,
  useMirrors,
  useUpdateEnvironment,
  type Environment,
} from './api';

const short = (sha: string | null | undefined) => sha?.slice(0, 12) ?? '';

/**
 * An environment's side of the configuration repository (ADR 0044): what it takes deployments
 * from, the branches and their checks, the deploy requests waiting on approvals here; on
 * production, the workspace's own git settings too.
 */
export function GitPanel({ env }: { env: Environment }) {
  return (
    <div className="flex flex-col gap-6">
      <SourcesForm env={env} />
      <Branches env={env} />
      <Requests env={env} />
      {env.isProduction ? <WorkspaceGit /> : null}
    </div>
  );
}

function SourcesForm({ env }: { env: Environment }) {
  const { t } = useTranslation();
  const update = useUpdateEnvironment();
  const [sources, setSources] = useState(env.branchSources ?? '');
  const [auto, setAuto] = useState(env.autoDeployFrom ?? '');
  const [approvals, setApprovals] = useState(String(env.requiredApprovals ?? 0));
  return (
    <section className="flex flex-col gap-3">
      <SectionHeader title={t('environments.git.sourcesTitle')} description={t('environments.git.sourcesHint')} />
      <form
        className="grid grid-cols-1 gap-2 sm:grid-cols-[1fr_1fr_8rem_auto] sm:items-end"
        onSubmit={(e) => {
          e.preventDefault();
          update.mutate(
            { id: env.id, branchSources: sources.trim(), autoDeployFrom: auto.trim(), requiredApprovals: Number(approvals) || 0 },
            { onSuccess: () => toast.success(t('environments.git.saved')), onError: (err) => toastApiError(err, t) },
          );
        }}
      >
        <label className="flex flex-col gap-1 text-sm">
          {t('environments.git.branchSources')}
          <Input className="font-mono" placeholder="feature/*" value={sources} onChange={(e) => setSources(e.target.value)} />
        </label>
        <label className="flex flex-col gap-1 text-sm">
          {t('environments.git.autoDeployFrom')}
          <Input className="font-mono" placeholder="development" value={auto} onChange={(e) => setAuto(e.target.value)} />
        </label>
        <label className="flex flex-col gap-1 text-sm">
          {t('environments.git.requiredApprovals')}
          <Input type="number" min={0} max={10} value={approvals} onChange={(e) => setApprovals(e.target.value)} />
        </label>
        <Button type="submit" variant="outline" disabled={update.isPending}>
          {t('environments.git.save')}
        </Button>
      </form>
    </section>
  );
}

function Branches({ env }: { env: Environment }) {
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

function Requests({ env }: { env: Environment }) {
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
                <span className="min-w-0 flex-1 [overflow-wrap:anywhere]">{r.title}</span>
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

/** The workspace's git: its repository, preview branches, content in git, mirrors. */
function WorkspaceGit() {
  const { t } = useTranslation();
  const settings = useGitSettings();
  const { previews, content } = useGitSettingMutations();
  const [previewPatterns, setPreviewPatterns] = useState<string | null>(null);
  const [contentPatterns, setContentPatterns] = useState<string | null>(null);
  if (settings.isLoading) return <CenteredSpinner />;
  if (settings.isError) return <LoadFailed onRetry={() => void settings.refetch()} />;
  const s = settings.data;
  if (!s?.repository) return null;
  return (
    <section className="flex flex-col gap-4">
      <SectionHeader title={t('environments.git.workspaceTitle')} description={t('environments.git.workspaceHint')} />
      {s.cloneUrl ? <p className="font-mono text-xs [overflow-wrap:anywhere]">git clone {s.cloneUrl}</p> : null}
      <PatternForm
        label={t('environments.git.previewBranches')}
        hint={t('environments.git.previewHint')}
        placeholder="feature/*"
        value={previewPatterns ?? s.previewBranches ?? ''}
        onChange={setPreviewPatterns}
        busy={previews.isPending}
        onSave={(v) => previews.mutate(v, { onSuccess: () => toast.success(t('environments.git.saved')), onError: (e) => toastApiError(e, t) })}
      />
      <PatternForm
        label={t('environments.git.contentInGit')}
        hint={t('environments.git.contentHint')}
        placeholder="blog/post, docs/*"
        value={contentPatterns ?? s.contentInGit ?? ''}
        onChange={setContentPatterns}
        busy={content.isPending}
        onSave={(v) =>
          content.mutate(v, {
            onSuccess: (r) => {
              toast.success(t('environments.git.contentSaved', { count: r.types.reduce((n, x) => n + x.count, 0) }));
              for (const w of r.warnings) toast.warning(w);
            },
            onError: (e) => toastApiError(e, t),
          })
        }
      />
      <Mirrors />
    </section>
  );
}

function PatternForm(props: {
  label: string;
  hint: string;
  placeholder: string;
  value: string;
  busy: boolean;
  onChange: (v: string) => void;
  onSave: (v: string) => void;
}) {
  const { t } = useTranslation();
  return (
    <form
      className="flex flex-col gap-1"
      onSubmit={(e) => {
        e.preventDefault();
        props.onSave(props.value.trim());
      }}
    >
      <label className="text-sm" htmlFor={props.label}>
        {props.label}
      </label>
      <div className="flex flex-col gap-2 sm:flex-row">
        <Input id={props.label} className="font-mono" placeholder={props.placeholder} value={props.value} onChange={(e) => props.onChange(e.target.value)} />
        <Button type="submit" variant="outline" disabled={props.busy}>
          {t('environments.git.save')}
        </Button>
      </div>
      <p className="text-xs text-muted-foreground">{props.hint}</p>
    </form>
  );
}

function Mirrors() {
  const { t } = useTranslation();
  const mirrors = useMirrors();
  const { add, remove } = useMirrorMutations();
  const [address, setAddress] = useState('');
  const [username, setUsername] = useState('');
  const [token, setToken] = useState('');
  if (mirrors.isLoading) return <CenteredSpinner />;
  if (mirrors.isError) return <LoadFailed onRetry={() => void mirrors.refetch()} />;
  return (
    <div className="flex flex-col gap-2">
      <p className="text-sm font-medium">{t('environments.git.mirrorsTitle')}</p>
      <p className="text-xs text-muted-foreground">{t('environments.git.mirrorsHint')}</p>
      {(mirrors.data ?? []).map((m) => (
        <div key={m.name} className="flex flex-wrap items-center gap-2 text-sm">
          <span className="min-w-0 flex-1 font-mono text-xs [overflow-wrap:anywhere]">{m.address}</span>
          {m.lastError ? <Badge tone="destructive">{m.lastError}</Badge> : null}
          <Button
            variant="ghost"
            size="icon"
            disabled={remove.isPending}
            aria-label={t('environments.git.removeMirror', { address: m.address })}
            onClick={() => remove.mutate(m.name, { onError: (e) => toastApiError(e, t) })}
          >
            <Trash2 className="h-4 w-4" />
          </Button>
        </div>
      ))}
      <form
        className="flex flex-col gap-2 sm:flex-row"
        onSubmit={(e) => {
          e.preventDefault();
          add.mutate(
            { address: address.trim(), username: username.trim(), token },
            {
              onSuccess: () => {
                setAddress('');
                setToken('');
              },
              onError: (err) => toastApiError(err, t),
            },
          );
        }}
      >
        <Input
          aria-label={t('environments.git.mirrorAddress')}
          placeholder="https://github.com/acme/config.git"
          value={address}
          onChange={(e) => setAddress(e.target.value)}
        />
        <Input className="sm:w-40" aria-label={t('environments.git.mirrorUser')} placeholder={t('environments.git.mirrorUser')} value={username} onChange={(e) => setUsername(e.target.value)} />
        <Input
          className="sm:w-48"
          type="password"
          autoComplete="off"
          aria-label={t('environments.git.mirrorToken')}
          placeholder={t('environments.git.mirrorToken')}
          value={token}
          onChange={(e) => setToken(e.target.value)}
        />
        <Button type="submit" variant="outline" disabled={!address.trim() || add.isPending}>
          <Plus className="h-4 w-4" /> {t('environments.git.addMirror')}
        </Button>
      </form>
    </div>
  );
}
