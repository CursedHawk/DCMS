import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { instancePath, usePluginHost } from '@dcms/plugin-ui';

/** What the plugin's console routes (`/admin/plugins/{app}/_chat/…`) answer; ChatDtos.cs on the server. */
export interface Author {
  id: string;
  name: string;
  kind: 'user' | 'guest' | 'team';
}

export interface Channel {
  id: string;
  kind: 'public' | 'private' | 'direct';
  name: string;
  topic: string | null;
  postPolicy: 'everyone' | 'moderators';
  allowGuests: boolean;
  slowModeSeconds: number;
  lastMessageAt: string;
  people: Author[] | null;
}

export interface Attachment {
  id: string;
  name: string;
  contentType: string;
  size: number;
}

export interface Message {
  id: string;
  parentId: string | null;
  author: Author;
  body: string | null;
  createdAt: string;
  editedAt: string | null;
  deleted: boolean;
  replyCount: number;
  reactions: { emoji: string; count: number }[];
  attachments: Attachment[];
}

export interface Member {
  id: string;
  name: string;
  kind: Author['kind'];
  role: 'member' | 'moderator' | 'owner';
  online: boolean;
  mutedUntil: string | null;
}

export interface Report {
  id: string;
  messageId: string;
  channelName: string;
  reporter: Author;
  author: Author | null;
  body: string | null;
  reason: string;
  createdAt: string;
  resolution: string | null;
}

export interface Ban {
  person: Author;
  until: string;
  reason: string | null;
}

export interface ChannelInput {
  name?: string;
  topic?: string;
  kind?: 'public' | 'private';
  allowGuests?: boolean;
  postPolicy?: Channel['postPolicy'];
  slowModeSeconds?: number;
}

/**
 * The console hints `plugin:chat:{channels|reports}` (ChatFlow.SignalConsolesAsync) invalidate
 * these prefixes, so open screens refetch when moderation changes elsewhere.
 */
export const CHANNELS = 'plugin:chat:channels';
export const REPORTS = 'plugin:chat:reports';

export function useChatApi(slug: string) {
  const { api } = usePluginHost();
  const qc = useQueryClient();
  const path = (p: string) => instancePath(slug, `/_chat${p}`);
  const refresh = (key: string) => () => qc.invalidateQueries({ queryKey: [key] });
  return {
    path,
    api,
    channels: () => api.get<Channel[]>(path('/channels')),
    messages: (channelId: string, parentId?: string | null) =>
      api.get<Message[]>(path(`/channels/${channelId}/messages${parentId ? `?parentId=${parentId}` : ''}`)),
    members: (channelId: string) => api.get<Member[]>(path(`/channels/${channelId}/members`)),
    people: (q: string) => api.get<Author[]>(path(`/people?q=${encodeURIComponent(q)}`)),
    reports: (resolved: boolean) => api.get<Report[]>(path(`/reports?resolved=${resolved}`)),
    bans: () => api.get<Ban[]>(path('/bans')),
    refreshChannels: refresh(CHANNELS),
    refreshReports: refresh(REPORTS),
  };
}

export function useChannels(slug: string) {
  const chat = useChatApi(slug);
  return useQuery({ queryKey: [CHANNELS, slug], queryFn: chat.channels });
}

export function useMessages(slug: string, channelId: string | null, parentId: string | null = null) {
  const chat = useChatApi(slug);
  return useQuery({
    queryKey: [CHANNELS, slug, channelId, 'messages', parentId],
    queryFn: () => chat.messages(channelId!, parentId),
    // Members write on the site; every post hints `plugin:chat:channels`, which refetches this.
    enabled: !!channelId,
  });
}

export function useMembers(slug: string, channelId: string | null) {
  const chat = useChatApi(slug);
  return useQuery({ queryKey: [CHANNELS, slug, channelId, 'members'], queryFn: () => chat.members(channelId!), enabled: !!channelId });
}

/** One mutation for every write: the path, the method and a body; refetches what it touches. */
export function useChatAction(slug: string) {
  const chat = useChatApi(slug);
  return useMutation({
    mutationFn: async ({ method, path, body }: { method: 'post' | 'put' | 'patch' | 'delete'; path: string; body?: unknown }) => {
      const url = chat.path(path);
      if (method === 'delete') return chat.api.del(url);
      return chat.api[method](url, body ?? {});
    },
    onSuccess: () => {
      void chat.refreshChannels();
      void chat.refreshReports();
    },
  });
}
