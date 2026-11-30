# ADR 0038: Chat — channels, direct messages and threads for a site's members

**Status:** accepted (2026-11-29) · kanban epic #671 · builds on ADR 0037 (WebSockets) and ADR 0022
(User Authentication)

## Context

The user asked for a chatting plugin "with channels, dms, etc.", and for everything to "work
nicely together". The first design grew Live Chat (`live-chat`) into it. On review the user wanted
the two **clearly distinguished**, and chose (2026-11-29):
- **Live Chat** stays support: a visitor talks to the AI assistant, and the team takes over from
  the console. #679 gave it a customisable widget served by the plugin.
- **Chat** is a new plugin (`chat`) for community: members talk to each other.
- The two are **fully independent**: no link and no dependency in either direction. They share
  only what every plugin shares, the site's sign-in and the WebSockets hub.
- Each has its own builder block.

Earlier decisions that still hold:
- Who may chat is configurable: signed-in site users only, or also guests with a nickname.
- The first version has everything: channels and direct messages, presence and typing,
  moderation, reactions, threads and files.
- Channels are created in the console, and by site users who hold a site permission.
- The site UI is a Mode A block and a Mode D component; Mode B uses the same client.

## Decision

1. **A plugin of its own**, `Dcms.Plugins.Chat` (+ `.Api`), with one app per tenant environment.
   Every feature is a switch in the app's settings: guests (off, read, post); direct messages
   (off, with people who share a channel, with anyone); threads; reactions; files and their size
   limit; presence; blocked words.
2. **Its own schema, `community`** (`CommunityDbContext`), apart from Live Chat's `chat`.
   - Tables: participants, channels, channel_members, messages, reactions, attachments and
     reports.
   - Every table is an environment entity under RLS, counted in tenant usage, swept on tenant
     delete and copied by environment duplication. Attachments and reports are not copied.
   - A direct conversation is a channel of kind `direct`. Its `DirectKey` is its members' sorted
     participant ids, so one set of people has one conversation (at most 20 people).
3. **Identity.**
   - A participant is the chat identity of one of three things:
     - a site user or visitor (`CurrentVisitorAsync`, which covers Visitor Authentication and
       User Authentication);
     - a guest;
     - a console member writing as the team.
   - A guest holds a time-limited, data-protected token bound to the app, carrying a
     server-chosen id and their nickname. It is sent as `X-Dcms-Chat-Guest`.
   - Guests reach only public channels that allow guests: anyone reads them where the app lets
     guests in at all (`read` or `post`), and only a nickname holder writes (`post`). Guests never
     get direct messages, typing indicators or file uploads, and need no token on the hub.
4. **Realtime on a plugin channel set, plus one extension to ADR 0037.**
   - A plugin's channel may say `subscribe: plugin` or `publish: plugin`; the set's `Authorize`
     delegate then decides.
   - A tenant's own channel config cannot name `plugin`. If a set has no authorizer, the hub
     refuses.
   - `room/{channelId}` carries a **public** channel's events.
   - Private channels and direct messages go to **each member's** `inbox/{subjectId}` (`self`). A
     removed or banned member stops receiving at once; no group eviction across replicas is
     needed.
   - `IWebSocketPush.SendManyAsync` sends one payload to many keys in a single backplane call.
   - `typing/{channelId}` is a browser publish, authorized by membership; the hub attaches the
     sender id.
   - Presence is an HTTP heartbeat with last-seen held in memory. This is a `shortcut:` per
     replica: move it to Redis when content-api runs replicas.
5. **Permissions.**
   - Site permissions, granted through User Authentication roles:
     `chat:{app}:channels:create` and `chat:{app}:chat:moderate`.
   - Console permissions: `plugin:chat:read` and `plugin:chat:manage`.
   - Channel roles are owner, moderator and member.
6. **Files** live in the media bucket under `tenants/{tenant}/environments/{environment}/chat/`,
   which tenant and environment deletion already sweep. A file is uploaded first and claimed by
   the message that carries it; an upload never sent is dropped a day later.
   - The type is sniffed, never taken from the client: images, PDF and plain text only.
   - The size is capped by the app's settings, at most 10 MB, and checked against the tenant's
     storage quota.
   - A file is served only to someone who can read its channel, with `nosniff`. Anything that is
     not an image is served as a download.
7. **The site client is served by the plugin** at `GET /api/{app}/chat.js`, the same approach as
   Live Chat's widget.
   - It renders in a shadow root and is customised through data attributes, `--dcms-chat-*`
     custom properties and `::part()`.
   - The Mode A block "Chat" and the Mode D component `dcms.chat` only place the host element and
     load the script.

## Consequences

- A tenant can run support chat, community chat, or both; neither needs the other.
- The WebSockets authorizer is generic: any plugin whose channels follow membership can use it.
- Presence and the per-address caps are per replica until content-api scales out.
