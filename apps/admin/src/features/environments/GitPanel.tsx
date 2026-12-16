import { Plus, Trash2 } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toast } from 'sonner';
import {
  Badge,
  Button,
  CenteredSpinner,
  Input,
  LoadFailed,
  SectionHeader,
  toastApiError,
} from '@dcms/ui';
import {
  useGitSettingMutations,
  useGitSettings,
  useMirrorMutations,
  useMirrors,
  type Environment,
} from './api';

/**
 * The workspace's own git settings (ADR 0044), on production: repository, preview branches,
 * content in git, mirrors. Branches, deploy requests and what each stage takes deployments from
 * are each solution's, on its page (ADR 0045 part 2).
 */
export function GitPanel({ env }: { env: Environment }) {
  return env.isProduction ? <WorkspaceGit /> : null;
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
      {s.lanes && s.lanes.length > 1 ? (
        <dl className="grid grid-cols-1 gap-x-4 gap-y-1 text-xs sm:grid-cols-[auto_1fr]">
          {s.lanes.map((lane) => (
            <div key={lane.id} className="contents">
              <dt className="text-muted-foreground">{lane.name}</dt>
              <dd className="font-mono [overflow-wrap:anywhere]">{lane.cloneUrl ? `git clone ${lane.cloneUrl}` : lane.repository}</dd>
            </div>
          ))}
        </dl>
      ) : s.cloneUrl ? (
        <p className="font-mono text-xs [overflow-wrap:anywhere]">git clone {s.cloneUrl}</p>
      ) : null}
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
