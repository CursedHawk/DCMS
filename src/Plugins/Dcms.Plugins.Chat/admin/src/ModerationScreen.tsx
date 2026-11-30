import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { ShieldAlert } from 'lucide-react';
import { Badge, Button, EmptyState, LoadFailed, Tabs, TabsContent, TabsList, TabsTrigger, toastApiError, useConfirm } from '@dcms/ui';
import { useCan, usePluginT, type PluginScreenProps } from '@dcms/plugin-ui';
import { REPORTS, useChatAction, useChatApi, type Report } from './api';

/**
 * Chat → Moderation (ADR 0038): the reports members filed, settled as dismissed, the message
 * removed, or its author banned; and who is banned. A new report rings the bell of everyone
 * who may read the chat, and open screens refetch on the `plugin:chat:reports` hint.
 */
export function ModerationScreen({ instance }: PluginScreenProps) {
  const slug = instance!.slug;
  const { t } = usePluginT();
  const [tab, setTab] = useState('open');
  return (
    <div className="mx-auto max-w-4xl space-y-4 p-4 md:p-6">
      <h1 className="text-xl font-semibold">{t('moderation.title')}</h1>
      <Tabs value={tab} onValueChange={setTab}>
        <TabsList>
          <TabsTrigger value="open">{t('moderation.open')}</TabsTrigger>
          <TabsTrigger value="resolved">{t('moderation.resolved')}</TabsTrigger>
          <TabsTrigger value="bans">{t('moderation.bans')}</TabsTrigger>
        </TabsList>
        <TabsContent value="open"><Reports slug={slug} resolved={false} /></TabsContent>
        <TabsContent value="resolved"><Reports slug={slug} resolved /></TabsContent>
        <TabsContent value="bans"><Bans slug={slug} /></TabsContent>
      </Tabs>
    </div>
  );
}

function Reports({ slug, resolved }: { slug: string; resolved: boolean }) {
  const { t, i18n } = usePluginT();
  const manage = useCan('manage');
  const confirm = useConfirm();
  const chat = useChatApi(slug);
  const action = useChatAction(slug);
  const reports = useQuery({ queryKey: [REPORTS, slug, resolved], queryFn: () => chat.reports(resolved) });

  const settle = async (r: Report, resolution: 'dismissed' | 'removed' | 'banned') => {
    if (resolution !== 'dismissed' && !(await confirm({
      title: t(`moderation.${resolution}Title`),
      description: t(`moderation.${resolution}Hint`, { name: r.author?.name ?? '' }),
      confirmLabel: t(`moderation.${resolution}`),
      destructive: true,
    }))) return;
    action.mutate({ method: 'post', path: `/reports/${r.id}`, body: { resolution } }, { onError: (e) => toastApiError(e, t) });
  };

  if (reports.isError) return <LoadFailed onRetry={() => void reports.refetch()} />;
  if (reports.data?.length === 0) {
    return <EmptyState icon={ShieldAlert} title={t(resolved ? 'moderation.noResolved' : 'moderation.noOpen')} />;
  }
  return (
    <ul className="space-y-3">
      {(reports.data ?? []).map((r) => (
        <li key={r.id} className="space-y-2 rounded-lg border bg-card p-4">
          <div className="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
            <span>#{r.channelName}</span>
            <span>·</span>
            <span>{t('moderation.by', { name: r.reporter.name })}</span>
            <span>·</span>
            <span>{new Date(r.createdAt).toLocaleString(i18n.language)}</span>
            {r.resolution ? <Badge tone="outline">{t(`moderation.${r.resolution}`)}</Badge> : null}
          </div>
          <p className="text-sm"><span className="font-medium">{t('moderation.reason')}</span> {r.reason}</p>
          <blockquote className="whitespace-pre-wrap break-words border-l-2 pl-3 text-sm text-muted-foreground">
            <span className="font-medium text-foreground">{r.author?.name ?? '—'}:</span> {r.body ?? t('moderation.gone')}
          </blockquote>
          {manage && !resolved ? (
            <div className="flex flex-wrap gap-2">
              <Button size="sm" variant="outline" disabled={action.isPending} onClick={() => void settle(r, 'dismissed')}>{t('moderation.dismissed')}</Button>
              <Button size="sm" variant="outline" disabled={action.isPending || r.body === null} onClick={() => void settle(r, 'removed')}>{t('moderation.removed')}</Button>
              <Button size="sm" variant="destructive" disabled={action.isPending || !r.author || r.author.kind === 'team'} onClick={() => void settle(r, 'banned')}>{t('moderation.banned')}</Button>
            </div>
          ) : null}
        </li>
      ))}
    </ul>
  );
}

function Bans({ slug }: { slug: string }) {
  const { t, i18n } = usePluginT();
  const manage = useCan('manage');
  const chat = useChatApi(slug);
  const action = useChatAction(slug);
  const bans = useQuery({ queryKey: [REPORTS, slug, 'bans'], queryFn: chat.bans });
  if (bans.isError) return <LoadFailed onRetry={() => void bans.refetch()} />;
  if (bans.data?.length === 0) return <EmptyState icon={ShieldAlert} title={t('moderation.noBans')} />;
  return (
    <ul className="divide-y rounded-lg border bg-card">
      {(bans.data ?? []).map((b) => (
        <li key={b.person.id} className="flex flex-wrap items-center gap-3 p-3 text-sm">
          <span className="font-medium">{b.person.name}</span>
          <span className="text-xs text-muted-foreground">
            {new Date(b.until).getFullYear() >= 9999 ? t('moderation.forever') : t('moderation.until', { date: new Date(b.until).toLocaleString(i18n.language) })}
          </span>
          {b.reason ? <span className="min-w-0 flex-1 truncate text-xs text-muted-foreground">{b.reason}</span> : <span className="flex-1" />}
          {manage ? (
            <Button size="sm" variant="outline" disabled={action.isPending}
              onClick={() => action.mutate({ method: 'delete', path: `/participants/${b.person.id}/ban` }, { onError: (e) => toastApiError(e, t) })}>
              {t('moderation.unban')}
            </Button>
          ) : null}
        </li>
      ))}
    </ul>
  );
}
