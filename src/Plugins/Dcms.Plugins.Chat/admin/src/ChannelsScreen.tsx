import { useEffect, useState } from 'react';
import { Hash, Lock, MessageCircle, Plus, Send, Trash2, Users } from 'lucide-react';
import {
  Badge,
  Button,
  cn,
  Dialog,
  DialogBody,
  DialogContent,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  EmptyState,
  Input,
  Label,
  Switch,
  toastApiError,
  useConfirm,
} from '@dcms/ui';
import { useCan, usePluginHost, usePluginT, type PluginScreenProps } from '@dcms/plugin-ui';
import { useChannels, useChatAction, useChatApi, useMembers, useMessages, type Attachment, type Channel, type ChannelInput, type Message } from './api';

const ICON = { public: Hash, private: Lock, direct: MessageCircle } as const;

/**
 * Chat → Channels (ADR 0038): every channel and conversation of the app. Members with
 * `manage` create and run channels, write as the team and remove messages; the site's members
 * see the team's words live, and each of theirs hints open consoles to refetch.
 */
export function ChannelsScreen({ instance }: PluginScreenProps) {
  const slug = instance!.slug;
  const { t } = usePluginT();
  const manage = useCan('manage');
  const channels = useChannels(slug);
  const [selected, setSelected] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const channel = channels.data?.find((c) => c.id === selected) ?? null;

  useEffect(() => {
    if (!selected && channels.data?.length) setSelected(channels.data[0].id);
  }, [selected, channels.data]);

  return (
    <div className="flex h-[calc(100vh-3.5rem)] flex-col md:flex-row">
      <aside className="max-h-60 shrink-0 overflow-y-auto border-b bg-card md:max-h-none md:w-72 md:border-b-0 md:border-r">
        <div className="flex h-12 items-center justify-between border-b px-4">
          <span className="font-semibold">{t('channels.title')}</span>
          {manage ? (
            <Button size="sm" variant="outline" onClick={() => setCreating(true)}>
              <Plus className="h-4 w-4" /> {t('channels.new')}
            </Button>
          ) : null}
        </div>
        {(channels.data ?? []).map((c) => {
          const Icon = ICON[c.kind];
          return (
            <button
              key={c.id}
              type="button"
              onClick={() => setSelected(c.id)}
              className={cn('flex w-full items-center gap-2 border-b px-4 py-2.5 text-left text-sm hover:bg-accent/40', selected === c.id && 'bg-accent')}
            >
              <Icon className="h-4 w-4 shrink-0 text-muted-foreground" />
              <span className="min-w-0 truncate">{label(c, t)}</span>
            </button>
          );
        })}
        {channels.data?.length === 0 ? <p className="px-4 py-6 text-sm text-muted-foreground">{t('channels.none')}</p> : null}
      </aside>
      {channel ? (
        <ChannelView key={channel.id} slug={slug} channel={channel} manage={manage} />
      ) : (
        <div className="flex flex-1 items-center justify-center p-6">
          <EmptyState icon={Hash} title={t('channels.title')} description={t('channels.pick')} />
        </div>
      )}
      {creating ? <ChannelDialog slug={slug} onClose={(id) => { setCreating(false); if (id) setSelected(id); }} /> : null}
    </div>
  );
}

function label(c: Channel, t: (key: string) => string) {
  return c.kind === 'direct' ? (c.people ?? []).map((p) => p.name).join(', ') || t('channels.direct') : c.name;
}

function ChannelView({ slug, channel, manage }: { slug: string; channel: Channel; manage: boolean }) {
  const { t, i18n } = usePluginT();
  const confirm = useConfirm();
  const messages = useMessages(slug, channel.id);
  const members = useMembers(slug, channel.id);
  const action = useChatAction(slug);
  const [draft, setDraft] = useState('');
  const [editing, setEditing] = useState(false);
  const [showMembers, setShowMembers] = useState(false);

  const send = () => {
    const body = draft.trim();
    if (!body) return;
    action.mutate(
      { method: 'post', path: `/channels/${channel.id}/messages`, body: { body } },
      { onSuccess: () => { setDraft(''); void messages.refetch(); }, onError: (e) => toastApiError(e, t) },
    );
  };

  const remove = async (m: Message) => {
    if (!(await confirm({ title: t('messages.removeTitle'), description: t('messages.removeHint'), confirmLabel: t('messages.remove'), destructive: true }))) return;
    action.mutate({ method: 'delete', path: `/messages/${m.id}` }, { onSuccess: () => void messages.refetch(), onError: (e) => toastApiError(e, t) });
  };

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-muted/20">
      <div className="flex min-h-12 flex-wrap items-center gap-2 border-b bg-card px-4 py-2">
        <span className="font-semibold">{label(channel, t)}</span>
        <Badge tone="outline">{t(`kind.${channel.kind}`)}</Badge>
        {channel.allowGuests ? <Badge tone="secondary">{t('channels.guests')}</Badge> : null}
        {channel.slowModeSeconds ? <Badge tone="secondary">{t('channels.slowBadge', { seconds: channel.slowModeSeconds })}</Badge> : null}
        {channel.topic ? <span className="truncate text-xs text-muted-foreground">{channel.topic}</span> : null}
        <span className="flex-1" />
        <Button size="sm" variant="ghost" onClick={() => setShowMembers((v) => !v)}>
          <Users className="h-4 w-4" /> {members.data?.length ?? 0}
        </Button>
        {manage && channel.kind !== 'direct' ? (
          <Button size="sm" variant="outline" onClick={() => setEditing(true)}>{t('channels.edit')}</Button>
        ) : null}
      </div>
      <div className="flex min-h-0 flex-1">
        <div className="flex min-w-0 flex-1 flex-col">
          <div className="flex-1 space-y-3 overflow-y-auto p-4">
            {(messages.data ?? []).map((m) => (
              <div key={m.id} className="group flex flex-col gap-0.5">
                <div className="flex items-baseline gap-2 text-xs text-muted-foreground">
                  <span className={cn('font-medium text-foreground', m.author.kind === 'team' && 'text-primary')}>
                    {m.author.kind === 'team' ? t('messages.team') : m.author.name}
                  </span>
                  {m.author.kind === 'guest' ? <Badge tone="outline">{t('messages.guest')}</Badge> : null}
                  <span>{new Date(m.createdAt).toLocaleString(i18n.language)}</span>
                  {m.editedAt ? <span>{t('messages.edited')}</span> : null}
                  {manage && !m.deleted ? (
                    <button type="button" className="ml-auto opacity-60 hover:opacity-100" aria-label={t('messages.remove')} onClick={() => void remove(m)}>
                      <Trash2 className="h-3.5 w-3.5" />
                    </button>
                  ) : null}
                </div>
                <div className={cn('whitespace-pre-wrap break-words text-sm', m.deleted && 'italic text-muted-foreground')}>
                  {m.deleted ? t('messages.removed') : m.body}
                </div>
                {m.attachments.length ? <Files slug={slug} files={m.attachments} /> : null}
                <div className="flex flex-wrap gap-1 text-xs text-muted-foreground">
                  {m.reactions.map((r) => <span key={r.emoji} className="rounded-full border px-1.5">{r.emoji} {r.count}</span>)}
                  {m.replyCount ? <span>{t('messages.replies', { count: m.replyCount })}</span> : null}
                </div>
              </div>
            ))}
            {messages.data?.length === 0 ? <p className="text-sm text-muted-foreground">{t('messages.none')}</p> : null}
          </div>
          {manage ? (
            <div className="flex gap-2 border-t bg-card p-3">
              <Input value={draft} onChange={(e) => setDraft(e.target.value)} placeholder={t('messages.asTeam')}
                onKeyDown={(e) => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); send(); } }} />
              <Button onClick={send} disabled={!draft.trim() || action.isPending}>
                <Send className="h-4 w-4" /> {t('messages.send')}
              </Button>
            </div>
          ) : null}
        </div>
        {showMembers ? <MembersPanel slug={slug} channel={channel} manage={manage} /> : null}
      </div>
      {editing ? <ChannelDialog slug={slug} channel={channel} onClose={() => setEditing(false)} /> : null}
    </div>
  );
}

function Files({ slug, files }: { slug: string; files: Attachment[] }) {
  const chat = useChatApi(slug);
  const open = async (f: Attachment) => {
    const url = await chat.api.fetchObjectUrl(chat.path(`/files/${f.id}`));
    window.open(url, '_blank', 'noopener');
  };
  return (
    <div className="flex flex-wrap gap-2">
      {files.map((f) => (
        <button key={f.id} type="button" onClick={() => void open(f)} className="rounded border bg-card px-2 py-1 text-xs hover:bg-accent/40">
          {f.name} · {Math.max(1, Math.round(f.size / 1024))} KB
        </button>
      ))}
    </div>
  );
}

function MembersPanel({ slug, channel, manage }: { slug: string; channel: Channel; manage: boolean }) {
  const { t } = usePluginT();
  const members = useMembers(slug, channel.id);
  const action = useChatAction(slug);
  const chat = useChatApi(slug);
  const [q, setQ] = useState('');
  const [found, setFound] = useState<{ id: string; name: string }[]>([]);
  const act = (method: 'post' | 'put' | 'delete', path: string, body?: unknown) =>
    action.mutate({ method, path: `/channels/${channel.id}/members${path}`, body }, { onSuccess: () => void members.refetch(), onError: (e) => toastApiError(e, t) });

  useEffect(() => {
    if (!manage || q.trim().length < 2) { setFound([]); return; }
    const timer = setTimeout(() => void chat.people(q).then(setFound, () => setFound([])), 250);
    return () => clearTimeout(timer);
    // chat is rebuilt each render; the query is what matters.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [q, manage]);

  return (
    <aside className="w-64 shrink-0 overflow-y-auto border-l bg-card p-3 text-sm">
      <p className="mb-2 font-semibold">{t('members.title')}</p>
      {manage && channel.kind !== 'direct' ? (
        <div className="mb-3 space-y-1">
          <Input value={q} onChange={(e) => setQ(e.target.value)} placeholder={t('members.add')} />
          {found.map((p) => (
            <button key={p.id} type="button" className="block w-full truncate rounded px-2 py-1 text-left hover:bg-accent/40"
              onClick={() => { act('post', '', { participantId: p.id }); setQ(''); }}>
              + {p.name}
            </button>
          ))}
        </div>
      ) : null}
      <ul className="space-y-2">
        {(members.data ?? []).map((m) => (
          <li key={m.id} className="space-y-1">
            <div className="flex items-center gap-1.5">
              <span className={cn('h-2 w-2 shrink-0 rounded-full', m.online ? 'bg-success' : 'bg-muted-foreground/30')} />
              <span className="min-w-0 truncate">{m.name}</span>
              {m.role !== 'member' ? <Badge tone="secondary">{t(`role.${m.role}`)}</Badge> : null}
              {m.mutedUntil ? <Badge tone="warning">{t('members.muted')}</Badge> : null}
            </div>
            {manage && channel.kind !== 'direct' ? (
              <div className="flex flex-wrap gap-1 pl-3.5">
                {m.kind === 'user' ? (
                  <button type="button" className="text-xs text-muted-foreground hover:text-foreground"
                    onClick={() => act('put', `/${m.id}/role`, { role: m.role === 'member' ? 'moderator' : 'member' })}>
                    {m.role === 'member' ? t('members.makeModerator') : t('members.makeMember')}
                  </button>
                ) : null}
                <button type="button" className="text-xs text-muted-foreground hover:text-foreground"
                  onClick={() => act('post', `/${m.id}/mute`, { minutes: m.mutedUntil ? 0 : 60 })}>
                  {m.mutedUntil ? t('members.unmute') : t('members.mute')}
                </button>
                <button type="button" className="text-xs text-destructive" onClick={() => act('delete', `/${m.id}`)}>
                  {t('members.remove')}
                </button>
              </div>
            ) : null}
          </li>
        ))}
      </ul>
    </aside>
  );
}

function ChannelDialog({ slug, channel, onClose }: { slug: string; channel?: Channel; onClose: (id?: string) => void }) {
  const { t } = usePluginT();
  const host = usePluginHost();
  const action = useChatAction(slug);
  const confirm = useConfirm();
  const [form, setForm] = useState<ChannelInput>({
    name: channel?.name ?? '',
    topic: channel?.topic ?? '',
    kind: channel?.kind === 'private' ? 'private' : 'public',
    allowGuests: channel?.allowGuests ?? false,
    postPolicy: channel?.postPolicy ?? 'everyone',
    slowModeSeconds: channel?.slowModeSeconds ?? 0,
  });
  const set = (patch: ChannelInput) => setForm((f) => ({ ...f, ...patch }));

  const save = () =>
    action.mutate(
      channel ? { method: 'patch', path: `/channels/${channel.id}`, body: form } : { method: 'post', path: '/channels', body: form },
      { onSuccess: (saved) => onClose((saved as Channel | undefined)?.id), onError: (e) => toastApiError(e, t) },
    );

  const archive = async () => {
    if (!channel || !(await confirm({ title: t('channels.archiveTitle', { name: channel.name }), description: t('channels.archiveHint'), confirmLabel: t('channels.archive'), destructive: true }))) return;
    action.mutate({ method: 'delete', path: `/channels/${channel.id}` }, { onSuccess: () => { onClose(); host.navigate(`/apps/${slug}/channels`); }, onError: (e) => toastApiError(e, t) });
  };

  return (
    <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{channel ? t('channels.edit') : t('channels.new')}</DialogTitle>
        </DialogHeader>
        <DialogBody className="space-y-3">
          <div className="space-y-1">
            <Label htmlFor="chat-name">{t('channels.name')}</Label>
            <Input id="chat-name" value={form.name} onChange={(e) => set({ name: e.target.value })} maxLength={80} />
          </div>
          <div className="space-y-1">
            <Label htmlFor="chat-topic">{t('channels.topic')}</Label>
            <Input id="chat-topic" value={form.topic} onChange={(e) => set({ topic: e.target.value })} maxLength={500} />
          </div>
          {!channel ? (
            <label className="flex items-center justify-between gap-3 text-sm">
              {t('channels.private')}
              <Switch checked={form.kind === 'private'} onCheckedChange={(on) => set({ kind: on ? 'private' : 'public', allowGuests: on ? false : form.allowGuests })} />
            </label>
          ) : null}
          {form.kind === 'public' ? (
            <label className="flex items-center justify-between gap-3 text-sm">
              {t('channels.allowGuests')}
              <Switch checked={!!form.allowGuests} onCheckedChange={(on) => set({ allowGuests: on })} />
            </label>
          ) : null}
          <label className="flex items-center justify-between gap-3 text-sm">
            {t('channels.announcements')}
            <Switch checked={form.postPolicy === 'moderators'} onCheckedChange={(on) => set({ postPolicy: on ? 'moderators' : 'everyone' })} />
          </label>
          <div className="space-y-1">
            <Label htmlFor="chat-slow">{t('channels.slowMode')}</Label>
            <Input id="chat-slow" type="number" min={0} max={3600} value={form.slowModeSeconds}
              onChange={(e) => set({ slowModeSeconds: Math.max(0, Number(e.target.value) || 0) })} />
          </div>
        </DialogBody>
        <DialogFooter>
          {channel ? <Button variant="destructive" onClick={() => void archive()}>{t('channels.archive')}</Button> : null}
          <span className="flex-1" />
          <Button variant="outline" onClick={() => onClose()}>{t('actions.cancel')}</Button>
          <Button onClick={save} disabled={!form.name?.trim() || action.isPending}>{t('actions.save')}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
