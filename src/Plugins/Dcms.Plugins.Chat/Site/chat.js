/*
 * Chat client (ADR 0038), served by the Chat plugin at /api/{app}/chat.js.
 *
 * The plugin appends the call: `(app, defaults)` — the app's slug and its name — so one file serves
 * every app and every site mode gets fixes with a deploy, not a rebuild.
 *
 * It mounts on `<div data-dcms-chat data-instance="{app}">` (or one it adds itself when loaded by
 * hand). Everything is a request to the app's routes (`/api/{app}/chat/…`); what others do arrives
 * on the app's WebSockets channels at `/hub/ws?instance={app}`, spoken in SignalR's JSON protocol:
 * `room/{channel}` for public channels, `inbox/{me}` for private ones and direct messages, and
 * `typing/{channel}`.
 *
 * Who is writing: the site's sign-in (the session cookie, or a visitor token the site keeps under
 * localStorage "dcms.visitor"), else a guest nickname where the app allows guests.
 *
 * Customising, all optional, on the host element:
 *   data-layout     inline (the chat in the page) | bubble (a launcher in a corner)
 *   data-position   right | left                     (bubble)
 *   data-open       present (not "false"): open on load (bubble)
 *   data-title      the heading; the app's name by default
 *   data-channel    the channel to open first, by name
 *   data-height     inline height in px
 *   data-theme      light | dark | auto
 *   data-accent     a colour; or set --dcms-chat-accent in CSS
 * CSS custom properties (inherited into the shadow root): --dcms-chat-accent, -accent-text,
 * -surface, -text, -muted, -border, -radius, -font, -shadow; the site theme's --dcms-color-brand
 * and --dcms-font-body are the defaults. Parts for ::part(): launcher, panel, header, sidebar,
 * channel, main, log, message, author, body, reactions, composer, input, send, thread, members.
 */
// eslint-disable-next-line @typescript-eslint/no-unused-expressions -- the plugin appends the call, per app.
(function (app, defaults) {
  'use strict';
  if (!app || typeof document === 'undefined' || !('attachShadow' in Element.prototype)) return;

  var RS = '\u001e';
  var BACKOFF = [1000, 2000, 5000, 10000, 30000];
  var EMOJI = ['👍', '❤️', '😂', '🎉', '😮', '😢'];
  var GUEST_KEY = 'dcms.chat.guest.' + app;
  var base = location.origin;
  var api = base + '/api/' + encodeURIComponent(app) + '/chat';
  var loader = document.currentScript;
  var byHand = !(loader && loader.hasAttribute('data-dcms-loader'));
  var current = null;

  var CSS =
    ':host{all:initial;display:block;font-family:var(--dcms-chat-font,var(--dcms-font-body,system-ui,sans-serif));font-size:14px;' +
    '--a:var(--dcms-chat-accent,var(--dcms-color-brand,#2563eb));--at:var(--dcms-chat-accent-text,#fff);--s:var(--dcms-chat-surface,#fff);' +
    '--t:var(--dcms-chat-text,#0f172a);--m:var(--dcms-chat-muted,#f1f5f9);--b:var(--dcms-chat-border,rgba(15,23,42,.12));' +
    '--r:var(--dcms-chat-radius,14px);--sh:var(--dcms-chat-shadow,0 12px 32px rgba(15,23,42,.18))}' +
    ':host([data-theme=dark]){--s:var(--dcms-chat-surface,#0f172a);--t:var(--dcms-chat-text,#f1f5f9);--m:var(--dcms-chat-muted,#1e293b);--b:var(--dcms-chat-border,rgba(241,245,249,.14))}' +
    '@media (prefers-color-scheme:dark){:host([data-theme=auto]){--s:var(--dcms-chat-surface,#0f172a);--t:var(--dcms-chat-text,#f1f5f9);--m:var(--dcms-chat-muted,#1e293b);--b:var(--dcms-chat-border,rgba(241,245,249,.14))}}' +
    '*{box-sizing:border-box}button{font:inherit;color:inherit;cursor:pointer}button:focus-visible,input:focus-visible{outline:2px solid var(--a);outline-offset:2px}' +
    '[hidden]{display:none!important}' +
    '.launcher{position:fixed;bottom:20px;z-index:2147483000;display:flex;align-items:center;gap:8px;height:56px;padding:0 20px;border:0;border-radius:28px;background:var(--a);color:var(--at);font-weight:600;box-shadow:var(--sh)}' +
    '.right{right:20px}.left{left:20px}.launcher .count{min-width:20px;padding:0 6px;border-radius:10px;background:var(--at);color:var(--a);font-size:12px}' +
    '.panel{display:flex;flex-direction:column;background:var(--s);color:var(--t);border:1px solid var(--b);border-radius:var(--r);overflow:hidden}' +
    '.inline{width:100%;height:var(--h,560px)}' +
    '.floating{position:fixed;bottom:88px;z-index:2147483000;width:min(720px,calc(100vw - 32px));height:min(600px,calc(100vh - 120px));box-shadow:var(--sh)}' +
    '.header{display:flex;align-items:center;gap:8px;padding:10px 14px;background:var(--a);color:var(--at);font-weight:600}' +
    '.header .grow{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.header button{border:0;background:transparent;font-size:18px;line-height:1;padding:2px 6px;border-radius:6px}' +
    '.body{flex:1;display:flex;min-height:0}' +
    '.sidebar{width:200px;flex:none;overflow-y:auto;border-right:1px solid var(--b);padding:8px 0;background:var(--m)}' +
    '.group{display:flex;align-items:center;justify-content:space-between;padding:8px 12px 4px;font-size:11px;font-weight:700;text-transform:uppercase;opacity:.65}' +
    '.group button{border:0;background:transparent;font-size:16px;line-height:1;opacity:.9}' +
    '.channel{display:flex;width:100%;align-items:center;gap:6px;border:0;background:transparent;padding:6px 12px;text-align:left}' +
    '.channel .name{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.channel.active{background:var(--s);font-weight:600}' +
    '.channel.unread .name{font-weight:700}.badge{min-width:18px;padding:0 5px;border-radius:9px;background:var(--a);color:var(--at);font-size:11px;text-align:center}' +
    '.main{flex:1;display:flex;flex-direction:column;min-width:0}' +
    '.bar{display:flex;align-items:center;gap:8px;padding:8px 12px;border-bottom:1px solid var(--b)}.bar .grow{flex:1;min-width:0}' +
    '.bar .title{font-weight:700}.bar .topic{font-size:12px;opacity:.7;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}' +
    '.ghost{border:1px solid var(--b);background:transparent;border-radius:8px;padding:4px 10px;font-size:13px}' +
    '.log{flex:1;overflow-y:auto;padding:8px 12px;display:flex;flex-direction:column;gap:2px}' +
    '.message{position:relative;padding:6px 8px;border-radius:8px}.message:hover{background:var(--m)}' +
    '.meta{display:flex;gap:6px;align-items:baseline;font-size:12px}.author{font-weight:700;font-size:13px}.time{opacity:.6}.tag{font-size:10px;border:1px solid var(--b);border-radius:6px;padding:0 4px;opacity:.8}' +
    '.text{white-space:pre-wrap;overflow-wrap:anywhere;line-height:1.4}.removed{font-style:italic;opacity:.6}' +
    '.reactions{display:flex;flex-wrap:wrap;gap:4px;margin-top:4px}.reaction{border:1px solid var(--b);background:var(--s);border-radius:12px;padding:0 8px;font-size:12px}.reaction.mine{border-color:var(--a)}' +
    '.tools{position:absolute;top:2px;right:6px;display:none;gap:2px;background:var(--s);border:1px solid var(--b);border-radius:8px;padding:2px}.message:hover .tools,.message:focus-within .tools{display:flex}' +
    '.tools button{border:0;background:transparent;padding:2px 6px;border-radius:6px;font-size:12px}' +
    '.picker{display:flex;gap:2px}.thread-link{border:0;background:transparent;color:var(--a);padding:2px 0;font-size:12px;font-weight:600}' +
    '.files{display:flex;flex-wrap:wrap;gap:6px;margin-top:4px}.files img{max-width:220px;max-height:180px;border-radius:8px;border:1px solid var(--b)}.files a{color:var(--a);font-size:13px}' +
    '.typing{min-height:18px;padding:0 14px;font-size:12px;opacity:.7}' +
    '.notice{margin:6px 12px;padding:8px 10px;border-radius:8px;background:var(--m);font-size:13px}' +
    '.composer{display:flex;gap:6px;align-items:center;padding:8px;border-top:1px solid var(--b)}' +
    '.input{flex:1;min-width:0;border:1px solid var(--b);border-radius:10px;padding:8px 10px;font:inherit;background:var(--s);color:var(--t)}' +
    '.send{border:0;border-radius:10px;padding:8px 14px;background:var(--a);color:var(--at);font-weight:600}.send:disabled{opacity:.6;cursor:default}' +
    '.attach{border:1px solid var(--b);background:transparent;border-radius:10px;padding:7px 10px}.pending{padding:0 12px;font-size:12px;opacity:.8}' +
    '.thread,.members{width:260px;flex:none;display:flex;flex-direction:column;border-left:1px solid var(--b);min-height:0}' +
    '.members ul{list-style:none;margin:0;padding:8px 12px;overflow-y:auto}.members li{display:flex;gap:6px;align-items:center;padding:3px 0}' +
    '.field{display:flex;flex-direction:column;gap:2px;font-size:12px}.field input[type=checkbox]{align-self:flex-start}' +
    '.tools-row{display:flex;flex-wrap:wrap;gap:4px;padding:0 0 6px 14px!important}.tools-row .ghost{padding:2px 8px;font-size:12px}' +
    '.dot{width:8px;height:8px;border-radius:4px;background:var(--b)}.dot.on{background:#16a34a}' +
    '.search{padding:8px 12px;display:flex;flex-direction:column;gap:4px}.search button{border:0;background:transparent;text-align:left;padding:4px 6px;border-radius:6px}.search button:hover{background:var(--m)}' +
    '@media (max-width:640px){.sidebar{width:120px}.thread,.members{position:absolute;inset:0;width:auto;background:var(--s);z-index:2}.body{position:relative}}';

  function attr(host, name, fallback) {
    var v = host.getAttribute(name);
    return v === null || v === '' ? fallback : v;
  }

  function el(tag, cls, text) {
    var n = document.createElement(tag);
    if (cls) {
      n.className = cls;
      n.setAttribute('part', cls);
    }
    if (text !== undefined && text !== null) n.textContent = text;
    return n;
  }

  function button(cls, text, label, onClick) {
    var b = el('button', cls, text);
    b.type = 'button';
    if (label) b.setAttribute('aria-label', label);
    b.addEventListener('click', onClick);
    return b;
  }

  function store(key, value) {
    try {
      if (value === undefined) return localStorage.getItem(key);
      if (value === null) localStorage.removeItem(key);
      else localStorage.setItem(key, value);
    } catch (e) { /* private mode */ }
    return null;
  }

  // --- who is asking ----------------------------------------------------------------------------

  /** The site's visitor session (site-runtime's accounts.ts keeps it), refreshed when expired. */
  function session() {
    try {
      var s = JSON.parse(store('dcms.visitor') || 'null');
      return s && typeof s.accessToken === 'string' && typeof s.refreshToken === 'string' && typeof s.instance === 'string' ? s : null;
    } catch (e) {
      return null;
    }
  }

  function expired(token) {
    try {
      var payload = JSON.parse(atob(token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/')));
      return typeof payload.exp === 'number' && payload.exp * 1000 < Date.now() + 30000;
    } catch (e) {
      return false;
    }
  }

  var refreshing = null;
  function visitorToken() {
    var s = session();
    if (!s) return Promise.resolve(null);
    if (!expired(s.accessToken)) return Promise.resolve(s.accessToken);
    if (!refreshing) {
      refreshing = fetch(base + '/api/' + encodeURIComponent(s.instance) + '/refresh', {
        method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ refreshToken: s.refreshToken }),
      }).then(function (res) {
        if (!res.ok) return null;
        return res.json().then(function (t) {
          if (!t || typeof t.accessToken !== 'string') return null;
          store('dcms.visitor', JSON.stringify({ instance: s.instance, accessToken: t.accessToken, refreshToken: t.refreshToken || s.refreshToken }));
          return t.accessToken;
        });
      }).catch(function () { return null; }).then(function (token) {
        refreshing = null;
        return token;
      });
    }
    return refreshing;
  }

  function headers(json) {
    return visitorToken().then(function (token) {
      var h = {};
      if (json) h['content-type'] = 'application/json';
      if (token) h.Authorization = 'Bearer ' + token;
      else if (store(GUEST_KEY)) h['X-Dcms-Chat-Guest'] = store(GUEST_KEY);
      return h;
    });
  }

  /** A request to the app's routes: the JSON answer, or a rejection carrying the server's words. */
  function call(method, path, body) {
    var form = typeof FormData !== 'undefined' && body instanceof FormData;
    return headers(body !== undefined && !form).then(function (h) {
      return fetch(api + path, {
        method: method, credentials: 'include', headers: h,
        body: body === undefined ? undefined : form ? body : JSON.stringify(body),
      });
    }).then(function (res) {
      if (res.status === 204) return null;
      return res.text().then(function (text) {
        var data = null;
        try { data = text ? JSON.parse(text) : null; } catch (e) { /* not JSON */ }
        if (!res.ok) {
          var err = new Error((data && (data.detail || data.title)) || 'Something went wrong. Try again.');
          err.status = res.status;
          throw err;
        }
        return data;
      });
    });
  }

  function mount(host) {
    if (host.shadowRoot || host.getAttribute('data-dcms-mounted') === 'true') return;
    host.setAttribute('data-dcms-mounted', 'true');
    if (current) current();
    var closed = false;

    var layout = attr(host, 'data-layout', 'inline') === 'bubble' ? 'bubble' : 'inline';
    var side = attr(host, 'data-position', 'right') === 'left' ? 'left' : 'right';
    var title = attr(host, 'data-title', defaults.title || 'Chat');
    var startChannel = (attr(host, 'data-channel', '') || '').replace(/^#/, '').toLowerCase();
    var theme = attr(host, 'data-theme', 'light');
    if (theme !== 'dark' && theme !== 'auto') theme = 'light';
    host.setAttribute('data-theme', theme);
    var accent = attr(host, 'data-accent', '');
    if (accent) host.style.setProperty('--dcms-chat-accent', accent);
    var height = Number.parseInt(attr(host, 'data-height', ''), 10);

    var root = host.attachShadow({ mode: 'open' });
    var style = document.createElement('style');
    style.textContent = CSS;
    root.appendChild(style);

    var panelId = 'dcms-chat-' + app;
    var panel = el('div', 'panel ' + (layout === 'inline' ? 'inline' : 'floating ' + side));
    panel.id = panelId;
    panel.setAttribute('role', layout === 'inline' ? 'region' : 'dialog');
    panel.setAttribute('aria-label', title);
    if (layout === 'inline' && height > 0) panel.style.setProperty('--h', Math.min(Math.max(height, 320), 1400) + 'px');

    var header = el('div', 'header');
    header.appendChild(el('span', 'grow', title));
    var launcher = null;
    var launcherCount = null;
    if (layout === 'bubble') {
      header.appendChild(button('close', '×', 'Close chat', function () { setOpen(false); launcher.focus(); }));
    }
    panel.appendChild(header);
    var noticeBox = el('div', 'notice');
    noticeBox.hidden = true;
    noticeBox.setAttribute('role', 'status');
    panel.appendChild(noticeBox);

    var bodyBox = el('div', 'body');
    var sidebar = el('nav', 'sidebar');
    sidebar.setAttribute('aria-label', 'Channels');
    var main = el('div', 'main');
    var bar = el('div', 'bar');
    var barText = el('div', 'grow');
    var barTitle = el('div', 'title');
    var barTopic = el('div', 'topic');
    barText.appendChild(barTitle);
    barText.appendChild(barTopic);
    bar.appendChild(barText);
    var joinButton = button('ghost', 'Join', null, function () { join(); });
    var membersButton = button('ghost', 'Members', 'Show members', function () { toggleMembers(); });
    var settingsButton = button('ghost', 'Settings', 'Channel settings', function () { channelSettings(); });
    var leaveButton = button('ghost', 'Leave', 'Leave the channel', function () { leave(); });
    bar.appendChild(joinButton);
    bar.appendChild(membersButton);
    bar.appendChild(settingsButton);
    bar.appendChild(leaveButton);
    var log = el('div', 'log');
    log.setAttribute('role', 'log');
    log.setAttribute('aria-live', 'polite');
    var typingLine = el('div', 'typing');
    var pendingLine = el('div', 'pending');
    var composer = composerFor(function (text, files) { return send(text, null, files); }, true);
    main.appendChild(bar);
    main.appendChild(log);
    main.appendChild(typingLine);
    main.appendChild(pendingLine);
    main.appendChild(composer.node);
    var side2 = el('div', 'thread');
    side2.hidden = true;
    bodyBox.appendChild(sidebar);
    bodyBox.appendChild(main);
    bodyBox.appendChild(side2);
    panel.appendChild(bodyBox);

    if (layout === 'bubble') {
      launcher = el('button', 'launcher ' + side);
      launcher.type = 'button';
      launcher.appendChild(el('span', null, title));
      launcherCount = el('span', 'count');
      launcherCount.hidden = true;
      launcher.appendChild(launcherCount);
      launcher.setAttribute('aria-controls', panelId);
      launcher.addEventListener('click', function () { setOpen(panel.hidden); });
      root.appendChild(launcher);
      panel.hidden = true;
      panel.addEventListener('keydown', function (e) {
        if (e.key === 'Escape') { setOpen(false); launcher.focus(); }
      });
    }
    root.appendChild(panel);

    function setOpen(open) {
      panel.hidden = !open;
      if (launcher) launcher.setAttribute('aria-expanded', String(open));
      if (open && selected) markRead(selected);
    }
    if (launcher) setOpen(host.hasAttribute('data-open') && host.getAttribute('data-open') !== 'false');

    // --- state --------------------------------------------------------------------------------

    var settings = null;
    var me = null;
    var channels = [];
    var selected = null;
    var membersOpen = false;
    var people = {};
    var socket = null;
    var retry = 0;
    var subscribed = {};
    var typingBy = {};
    var lastTyping = 0;
    var beat = null;

    function say(text) {
      noticeBox.textContent = text || '';
      noticeBox.hidden = !text;
    }

    function fail(err) {
      say(err && err.message ? err.message : 'Something went wrong. Try again.');
    }

    function find(id) {
      for (var i = 0; i < channels.length; i++) if (channels[i].id === id) return channels[i];
      return null;
    }

    function nameOf(c) {
      if (c.kind !== 'direct') return (c.kind === 'private' ? '🔒 ' : '# ') + c.name;
      var names = [];
      for (var i = 0; i < (c.people || []).length; i++) names.push(c.people[i].name);
      return names.join(', ') || 'Direct message';
    }

    /** Runs the channel: its owners and moderators, and the app's moderators. */
    function moderates(c) {
      return !!me && me.kind === 'user' && c.kind !== 'direct' && (me.canModerate || c.role === 'owner' || c.role === 'moderator');
    }

    function canPost(c) {
      if (!me || (me.bannedUntil && new Date(me.bannedUntil) > new Date())) return false;
      if (me.kind === 'guest' && (!c.allowGuests || c.kind !== 'public')) return false;
      return c.postPolicy !== 'moderators' || me.canModerate || c.role === 'owner' || c.role === 'moderator';
    }

    // --- the sidebar ----------------------------------------------------------------------------

    function renderSidebar() {
      sidebar.textContent = '';
      var rooms = [], directs = [], total = 0;
      for (var i = 0; i < channels.length; i++) {
        (channels[i].kind === 'direct' ? directs : rooms).push(channels[i]);
        total += channels[i].unread || 0;
      }
      var head = el('div', 'group');
      head.appendChild(el('span', null, 'Channels'));
      if (me && me.canCreateChannels) head.appendChild(button(null, '+', 'New channel', newChannel));
      sidebar.appendChild(head);
      rooms.forEach(item);
      if (me && me.canModerate) {
        var mod = el('div', 'group');
        mod.appendChild(el('span', null, 'Moderation'));
        sidebar.appendChild(mod);
        sidebar.appendChild(button('channel', null, 'Reports', reports)).appendChild(el('span', 'name', '⚑ Reports'));
      }
      if (settings && settings.directMessages !== 'off' && me && me.kind === 'user') {
        var dm = el('div', 'group');
        dm.appendChild(el('span', null, 'Direct'));
        dm.appendChild(button(null, '+', 'New direct message', newDirect));
        sidebar.appendChild(dm);
        directs.forEach(item);
      }
      if (launcherCount) {
        launcherCount.textContent = total > 99 ? '99+' : String(total);
        launcherCount.hidden = total === 0;
      }
    }

    function item(c) {
      var b = button('channel' + (c.id === selected ? ' active' : '') + (c.unread ? ' unread' : ''), null, null, function () { open(c.id); });
      b.appendChild(el('span', 'name', nameOf(c)));
      if (c.unread && c.id !== selected) b.appendChild(el('span', 'badge', c.unread > 99 ? '99+' : String(c.unread)));
      if (c.id === selected) b.setAttribute('aria-current', 'true');
      sidebar.appendChild(b);
    }

    function newChannel() {
      showSide('New channel', function (box) {
        var form = el('form', 'search');
        var name = el('input', 'input');
        name.placeholder = 'Channel name';
        name.maxLength = 80;
        name.setAttribute('aria-label', 'Channel name');
        var priv = document.createElement('label');
        var check = document.createElement('input');
        check.type = 'checkbox';
        priv.appendChild(check);
        priv.appendChild(document.createTextNode(' Private'));
        var create = el('button', 'send', 'Create');
        create.type = 'submit';
        form.appendChild(name);
        form.appendChild(priv);
        form.appendChild(create);
        form.addEventListener('submit', function (e) {
          e.preventDefault();
          call('POST', '/channels', { name: name.value, kind: check.checked ? 'private' : 'public' }).then(function (c) {
            channels.push(c);
            closeSide();
            open(c.id);
          }, fail);
        });
        box.appendChild(form);
        name.focus();
      });
    }

    function newDirect() {
      showSide('New direct message', function (box) {
        var wrap = el('div', 'search');
        var q = el('input', 'input');
        q.placeholder = 'Find someone by name';
        q.setAttribute('aria-label', 'Find someone by name');
        var results = el('div', null);
        var timer = null;
        q.addEventListener('input', function () {
          clearTimeout(timer);
          timer = setTimeout(function () {
            call('GET', '/people?q=' + encodeURIComponent(q.value)).then(function (list) {
              results.textContent = '';
              (list || []).forEach(function (p) {
                results.appendChild(button(null, p.name, null, function () {
                  call('POST', '/direct', { people: [p.id] }).then(function (c) {
                    if (!find(c.id)) channels.push(c);
                    closeSide();
                    open(c.id);
                  }, fail);
                }));
              });
              if (!list || !list.length) results.appendChild(el('div', 'pending', 'Nobody found.'));
            }, fail);
          }, 250);
        });
        wrap.appendChild(q);
        wrap.appendChild(results);
        box.appendChild(wrap);
        q.focus();
        q.dispatchEvent(new Event('input'));
      });
    }

    // --- a channel ------------------------------------------------------------------------------

    function open(id) {
      var c = find(id);
      if (!c) return;
      if (selected && selected !== id) unsubscribeTyping(selected);
      selected = id;
      closeSide();
      typingBy = {};
      renderTyping();
      barTitle.textContent = nameOf(c);
      barTopic.textContent = c.topic || '';
      barTopic.hidden = !c.topic;
      joinButton.hidden = c.joined || c.kind !== 'public' || !me || !canPost(c);
      settingsButton.hidden = !moderates(c);
      leaveButton.hidden = !c.joined || c.role === 'owner';
      renderComposer(composer, c);
      renderSidebar();
      log.textContent = '';
      load(c, null, log);
      subscribeChannel(c);
      if (settings.presence && me && me.kind === 'user') subscribe('typing', c.id.replace(/-/g, ''));
      loadMembers(c);
      if (membersOpen) renderMembers();
    }

    var PAGE = 50;
    function load(c, parentId, target) {
      return call('GET', '/channels/' + c.id + '/messages' + (parentId ? '?parentId=' + parentId : '')).then(function (list) {
        target.textContent = '';
        list = list || [];
        list.forEach(function (m) { target.appendChild(render(m, c)); });
        if (!parentId && list.length >= PAGE) target.insertBefore(earlier(c, list[0].createdAt), target.firstChild);
        target.scrollTop = target.scrollHeight;
        if (!parentId) markRead(c.id);
      }, fail);
    }

    /** Older messages, a page at a time, above what is shown. */
    function earlier(c, before) {
      var more = button('thread-link', 'Load earlier messages', null, function () {
        more.disabled = true;
        call('GET', '/channels/' + c.id + '/messages?before=' + encodeURIComponent(before)).then(function (list) {
          if (selected !== c.id) return;
          list = list || [];
          var height = log.scrollHeight;
          var anchor = more.nextSibling;
          more.parentNode.removeChild(more);
          list.forEach(function (m) {
            if (!log.querySelector('[data-id="' + m.id + '"]')) log.insertBefore(render(m, c), anchor);
          });
          if (list.length >= PAGE) log.insertBefore(earlier(c, list[0].createdAt), log.firstChild);
          log.scrollTop += log.scrollHeight - height;
        }, function (err) { more.disabled = false; fail(err); });
      });
      return more;
    }

    function leave() {
      var c = find(selected);
      if (!c || !window.confirm('Leave ' + nameOf(c) + '?')) return;
      call('POST', '/channels/' + c.id + '/leave').then(function () {
        if (c.kind === 'public') {
          c.joined = false;
          c.role = null;
          open(c.id);
        } else {
          channels = channels.filter(function (x) { return x.id !== c.id; });
          selected = null;
          if (channels.length) open(channels[0].id);
          else log.textContent = '';
          renderSidebar();
        }
      }, fail);
    }

    function field(box, label, input) {
      var wrap = document.createElement('label');
      wrap.className = 'field';
      wrap.appendChild(el('span', null, label));
      wrap.appendChild(input);
      box.appendChild(wrap);
      return input;
    }

    function channelSettings() {
      var c = find(selected);
      if (!c || !moderates(c)) return;
      showSide('Channel settings', function (box) {
        var form = el('form', 'search');
        var name = field(form, 'Name', el('input', 'input'));
        name.value = c.name;
        name.maxLength = 80;
        var topic = field(form, 'Topic', el('input', 'input'));
        topic.value = c.topic || '';
        topic.maxLength = 500;
        var slow = field(form, 'Slow mode (seconds between a member’s messages)', el('input', 'input'));
        slow.type = 'number';
        slow.min = '0';
        slow.max = '3600';
        slow.value = String(c.slowModeSeconds || 0);
        var only = document.createElement('input');
        only.type = 'checkbox';
        only.checked = c.postPolicy === 'moderators';
        field(form, 'Only moderators post', only);
        var guests = document.createElement('input');
        guests.type = 'checkbox';
        guests.checked = !!c.allowGuests;
        if (c.kind === 'public' && settings.guests !== 'off') field(form, 'Guests may join in', guests);
        var save = el('button', 'send', 'Save');
        save.type = 'submit';
        form.appendChild(save);
        form.addEventListener('submit', function (e) {
          e.preventDefault();
          call('PATCH', '/channels/' + c.id, {
            name: name.value, topic: topic.value, slowModeSeconds: Number.parseInt(slow.value, 10) || 0,
            postPolicy: only.checked ? 'moderators' : 'everyone', allowGuests: guests.checked,
          }).then(function (updated) {
            var keep = { joined: c.joined, role: c.role, unread: c.unread };
            Object.assign(c, updated, keep);
            open(c.id);
          }, fail);
        });
        box.appendChild(form);
        box.appendChild(button('ghost', 'Archive channel', null, function () {
          if (!window.confirm('Archive ' + nameOf(c) + '? It leaves everyone’s list; its messages stay stored.')) return;
          call('DELETE', '/channels/' + c.id).catch(fail);
        }));
      });
    }

    function reports() {
      showSide('Reports', function (box) {
        var list = el('div', 'search');
        box.appendChild(list);
        call('GET', '/reports').then(function (open) {
          (open || []).forEach(function (r) {
            var card = el('div', 'notice');
            card.appendChild(el('div', 'meta', '#' + r.channelName + ' · reported by ' + r.reporter.name));
            card.appendChild(el('div', 'text', (r.author ? r.author.name + ': ' : '') + (r.body === null ? '(removed)' : r.body)));
            card.appendChild(el('div', 'time', 'Reason: ' + r.reason));
            ['dismissed', 'removed', 'banned'].forEach(function (how) {
              var label = how === 'dismissed' ? 'Dismiss' : how === 'removed' ? 'Remove message' : 'Ban author';
              card.appendChild(button('ghost', label, null, function () {
                if (how !== 'dismissed' && !window.confirm(label + '?')) return;
                call('POST', '/reports/' + r.id, { resolution: how }).then(function () { card.parentNode.removeChild(card); }, fail);
              }));
            });
            list.appendChild(card);
          });
          if (!open || !open.length) list.appendChild(el('div', 'pending', 'No open reports.'));
        }, fail);
      });
    }

    function markRead(id) {
      var c = find(id);
      if (!c || panel.hidden) return;
      if (c.unread) {
        c.unread = 0;
        renderSidebar();
      }
      if (c.joined) call('POST', '/channels/' + id + '/read').catch(function () { /* next time */ });
    }

    function join() {
      call('POST', '/channels/' + selected + '/join').then(function (c) {
        var mine = find(c.id);
        mine.joined = true;
        mine.role = c.role;
        joinButton.hidden = true;
        subscribeChannel(mine);
      }, fail);
    }

    var members = [];
    function loadMembers(c) {
      call('GET', '/channels/' + c.id + '/members').then(function (list) {
        if (selected !== c.id) return;
        members = list || [];
        for (var i = 0; i < members.length; i++) if (members[i].subject) people[members[i].subject] = members[i].name;
        membersButton.textContent = 'Members (' + members.length + ')';
        if (membersOpen) renderMembers();
      }, function () { /* the list is a nicety */ });
    }

    function toggleMembers() {
      membersOpen = !membersOpen;
      if (membersOpen) renderMembers();
      else closeSide();
    }

    function renderMembers() {
      showSide('Members', function (box) {
        var ul = el('ul', null);
        members.forEach(function (m) {
          var li = el('li', null);
          if (settings.presence) {
            var dot = el('span', 'dot' + (m.online ? ' on' : ''));
            dot.setAttribute('aria-label', m.online ? 'Online' : 'Offline');
            li.appendChild(dot);
          }
          li.appendChild(el('span', null, m.name));
          if (m.role !== 'member') li.appendChild(el('span', 'tag', m.role));
          if (m.kind === 'guest') li.appendChild(el('span', 'tag', 'guest'));
          if (m.mutedUntil) li.appendChild(el('span', 'tag', 'muted'));
          ul.appendChild(li);
          var c = find(selected);
          if (c && moderates(c) && m.id !== me.id) ul.appendChild(memberTools(c, m));
        });
        var c = find(selected);
        if (c && moderates(c)) box.appendChild(addPeople(c));
        box.appendChild(ul);
      }, 'members');
    }

    function memberAction(method, path, body) {
      call(method, '/channels/' + selected + '/members' + path, body).then(function () { loadMembers(find(selected)); }, fail);
    }

    function memberTools(c, m) {
      var row = el('li', 'tools-row');
      row.appendChild(button('ghost', m.mutedUntil ? 'Unmute' : 'Mute 1 h', null, function () {
        memberAction('POST', '/' + m.id + '/mute', { minutes: m.mutedUntil ? 0 : 60 });
      }));
      if (m.kind === 'user' && (c.role === 'owner' || me.canModerate)) {
        row.appendChild(button('ghost', m.role === 'member' ? 'Make moderator' : 'Make member', null, function () {
          memberAction('PUT', '/' + m.id + '/role', { role: m.role === 'member' ? 'moderator' : 'member' });
        }));
      }
      row.appendChild(button('ghost', 'Remove', null, function () {
        if (window.confirm('Remove ' + m.name + ' from the channel?')) memberAction('DELETE', '/' + m.id);
      }));
      if (me.canModerate) {
        row.appendChild(button('ghost', 'Ban', null, function () {
          var reason = window.prompt('Ban ' + m.name + ' from the whole chat. Why?');
          if (reason === null) return;
          call('POST', '/participants/' + m.id + '/ban', { reason: reason }).then(function () { say(m.name + ' is banned.'); }, fail);
        }));
      }
      return row;
    }

    function addPeople(c) {
      var wrap = el('div', 'search');
      var q = el('input', 'input');
      q.placeholder = 'Add someone by name';
      q.setAttribute('aria-label', 'Add someone by name');
      var results = el('div', null);
      var timer = null;
      q.addEventListener('input', function () {
        clearTimeout(timer);
        if (q.value.trim().length < 2) { results.textContent = ''; return; }
        timer = setTimeout(function () {
          call('GET', '/channels/' + c.id + '/candidates?q=' + encodeURIComponent(q.value)).then(function (list) {
            results.textContent = '';
            (list || []).forEach(function (p) {
              results.appendChild(button(null, '+ ' + p.name, null, function () {
                q.value = '';
                results.textContent = '';
                memberAction('POST', '', { participantId: p.id });
              }));
            });
          }, fail);
        }, 250);
      });
      wrap.appendChild(q);
      wrap.appendChild(results);
      return wrap;
    }

    function showSide(heading, fill, cls) {
      side2.textContent = '';
      side2.className = cls || 'thread';
      side2.setAttribute('part', cls || 'thread');
      var top = el('div', 'bar');
      top.appendChild(el('div', 'grow title', heading));
      top.appendChild(button('ghost', '×', 'Close', function () { membersOpen = false; closeSide(); }));
      side2.appendChild(top);
      fill(side2);
      side2.hidden = false;
    }

    function closeSide() {
      side2.hidden = true;
      side2.textContent = '';
    }

    // --- messages -------------------------------------------------------------------------------

    function time(iso) {
      var d = new Date(iso);
      var today = new Date().toDateString() === d.toDateString();
      return today ? d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : d.toLocaleString([], { dateStyle: 'short', timeStyle: 'short' });
    }

    function render(m, c) {
      var row = el('div', 'message');
      row.setAttribute('data-id', m.id);
      var meta = el('div', 'meta');
      meta.appendChild(el('span', 'author', m.author.kind === 'team' ? 'Team' : m.author.name));
      if (m.author.kind === 'guest') meta.appendChild(el('span', 'tag', 'guest'));
      if (m.author.kind === 'team') meta.appendChild(el('span', 'tag', 'staff'));
      meta.appendChild(el('span', 'time', time(m.createdAt)));
      if (m.editedAt && !m.deleted) meta.appendChild(el('span', 'time', '(edited)'));
      row.appendChild(meta);
      row.appendChild(el('div', 'text' + (m.deleted ? ' removed' : ''), m.deleted ? 'Message removed' : m.body));
      if (!m.deleted && m.attachments && m.attachments.length) row.appendChild(files(m.attachments));
      var reactions = el('div', 'reactions');
      (m.reactions || []).forEach(function (r) { reactions.appendChild(reactionChip(m, r)); });
      row.appendChild(reactions);
      if (!m.parentId && settings.threads) {
        var link = button('thread-link', m.replyCount ? m.replyCount + (m.replyCount === 1 ? ' reply' : ' replies') : '', null, function () { openThread(m, c); });
        link.hidden = !m.replyCount;
        row.appendChild(link);
      }
      if (!m.deleted && me) row.appendChild(tools(m, c));
      row._message = m;
      return row;
    }

    function reactionChip(m, r) {
      var chip = button('reaction' + (r.mine ? ' mine' : ''), r.emoji + ' ' + r.count, (r.mine ? 'Remove ' : 'React ') + r.emoji, function () {
        react(m, r.emoji, !r.mine);
      });
      chip.setAttribute('aria-pressed', String(!!r.mine));
      return chip;
    }

    function tools(m, c) {
      var box = el('div', 'tools');
      var mine = m.author.id === me.id;
      if (settings.reactions && !me.bannedUntil && (me.kind !== 'guest' || c.allowGuests)) {
        var picker = el('span', 'picker');
        EMOJI.forEach(function (e) { picker.appendChild(button(null, e, 'React ' + e, function () { react(m, e, true); })); });
        box.appendChild(picker);
      }
      if (!m.parentId && settings.threads && canPost(c)) box.appendChild(button(null, 'Reply', 'Reply in thread', function () { openThread(m, c); }));
      if (mine) box.appendChild(button(null, 'Edit', 'Edit message', function () { edit(m); }));
      if (mine || me.canModerate || c.role === 'owner' || c.role === 'moderator') {
        box.appendChild(button(null, 'Delete', 'Delete message', function () {
          if (window.confirm('Delete this message?')) call('DELETE', '/messages/' + m.id).catch(fail);
        }));
      }
      if (!mine) {
        box.appendChild(button(null, 'Report', 'Report message', function () {
          var reason = window.prompt('What is wrong with this message?');
          if (reason) call('POST', '/messages/' + m.id + '/report', { reason: reason }).then(function () { say('Thanks. The moderators will look at it.'); }, fail);
        }));
      }
      return box;
    }

    function files(list) {
      var box = el('div', 'files');
      list.forEach(function (f) {
        if (f.contentType.indexOf('image/') === 0) {
          var img = document.createElement('img');
          img.alt = f.name;
          box.appendChild(img);
          blob(f).then(function (url) { img.src = url; });
        } else {
          var a = el('a', null, f.name);
          a.href = '#';
          a.addEventListener('click', function (e) {
            e.preventDefault();
            blob(f).then(function (url) {
              var link = document.createElement('a');
              link.href = url;
              link.download = f.name;
              link.click();
            });
          });
          box.appendChild(a);
        }
      });
      return box;
    }

    function blob(f) {
      return headers(false).then(function (h) {
        return fetch(base + f.url, { credentials: 'include', headers: h });
      }).then(function (res) { return res.ok ? res.blob() : null; }).then(function (b) {
        return b ? URL.createObjectURL(b) : '';
      }).catch(function () { return ''; });
    }

    function react(m, emoji, on) {
      call(on ? 'PUT' : 'DELETE', '/messages/' + m.id + '/reactions/' + encodeURIComponent(emoji)).catch(fail);
    }

    function edit(m) {
      var text = window.prompt('Edit your message', m.body || '');
      if (text !== null && text.trim() && text !== m.body) call('PATCH', '/messages/' + m.id, { body: text }).catch(fail);
    }

    function openThread(m, c) {
      membersOpen = false;
      showSide('Thread', function (box) {
        var start = el('div', 'log');
        start.appendChild(render(m, c));
        var replies = el('div', 'log');
        replies.setAttribute('data-thread', m.id);
        box.appendChild(start);
        box.appendChild(replies);
        if (canPost(c)) box.appendChild(composerFor(function (text) { return send(text, m.id, []); }, false).node);
        load(c, m.id, replies);
      });
    }

    // --- writing --------------------------------------------------------------------------------

    function composerFor(submit, withFiles) {
      var form = el('form', 'composer');
      var input = el('input', 'input');
      input.type = 'text';
      input.maxLength = 4000;
      input.autocomplete = 'off';
      input.placeholder = 'Write a message…';
      input.setAttribute('aria-label', 'Message');
      var picked = [];
      var fileInput = null;
      var attach = null;
      if (withFiles) {
        fileInput = document.createElement('input');
        fileInput.type = 'file';
        fileInput.accept = 'image/png,image/jpeg,image/gif,image/webp,application/pdf,text/plain';
        fileInput.hidden = true;
        attach = button('attach', '📎', 'Attach a file', function () { fileInput.click(); });
        fileInput.addEventListener('change', function () {
          var file = fileInput.files && fileInput.files[0];
          fileInput.value = '';
          if (!file || !selected) return;
          var data = new FormData();
          data.append('file', file, file.name);
          pendingLine.textContent = 'Uploading ' + file.name + '…';
          call('POST', '/channels/' + selected + '/files', data).then(function (a) {
            picked.push(a);
            pendingLine.textContent = 'Attached: ' + picked.map(function (p) { return p.name; }).join(', ');
          }, function (err) { pendingLine.textContent = ''; fail(err); });
        });
        form.appendChild(fileInput);
        form.appendChild(attach);
      }
      var go = el('button', 'send', 'Send');
      go.type = 'submit';
      form.appendChild(input);
      form.appendChild(go);
      input.addEventListener('input', typing);
      form.addEventListener('submit', function (e) {
        e.preventDefault();
        var text = input.value.trim();
        if ((!text && !picked.length) || go.disabled) return;
        go.disabled = true;
        submit(text, picked.map(function (p) { return p.id; })).then(function () {
          input.value = '';
          picked = [];
          pendingLine.textContent = '';
        }, fail).then(function () { go.disabled = false; input.focus(); });
      });
      return { node: form, input: input, send: go, attach: attach };
    }

    /** What the composer offers in this channel: writing, a name to write as a guest, or why not. */
    function renderComposer(cmp, c) {
      var guestForm = composer.node.parentNode && main.querySelector('.guest');
      if (guestForm) guestForm.parentNode.removeChild(guestForm);
      var allowed = canPost(c);
      cmp.node.hidden = !allowed;
      if (cmp.attach) cmp.attach.hidden = !(settings.attachments && me && me.kind === 'user');
      if (allowed) return;
      var why = el('div', 'notice guest');
      if (!me && settings.guests === 'post' && c.allowGuests) {
        var form = el('form', 'composer');
        var name = el('input', 'input');
        name.placeholder = 'Pick a name to join in';
        name.maxLength = 32;
        name.setAttribute('aria-label', 'Your name');
        var go = el('button', 'send', 'Join');
        go.type = 'submit';
        form.appendChild(name);
        form.appendChild(go);
        form.addEventListener('submit', function (e) {
          e.preventDefault();
          call('POST', '/guest', { name: name.value }).then(function (r) {
            store(GUEST_KEY, r.token);
            me = r.me;
            say('');
            open(selected);
          }, fail);
        });
        why.appendChild(form);
      } else if (me && me.bannedUntil) {
        why.textContent = 'You can read along, but writing is closed to you.';
      } else if (!me) {
        why.textContent = 'Sign in to join the conversation.';
      } else {
        why.textContent = c.postPolicy === 'moderators' ? 'Only moderators post in this channel.' : 'Sign in to write here.';
      }
      main.appendChild(why);
    }

    function send(text, parentId, attachments) {
      if (!selected) return Promise.resolve();
      var c = find(selected);
      publishTyping(true);
      return call('POST', '/channels/' + selected + '/messages', { body: text, parentId: parentId, attachments: attachments }).then(function (m) {
        if (c && !c.joined && me.kind !== 'team') {
          c.joined = true;
          joinButton.hidden = true;
          subscribeChannel(c);
        }
        place(m);
      });
    }

    // --- realtime -------------------------------------------------------------------------------

    // A message we sent arrives twice: from our own request and from the hub.
    var placed = {};
    function place(m) {
      var c = find(m.channelId);
      if (!c || placed[m.id]) return;
      placed[m.id] = true;
      if (m.channelId !== selected) {
        if (!m.parentId && (!me || m.author.id !== me.id)) {
          c.unread = (c.unread || 0) + 1;
          renderSidebar();
        }
        return;
      }
      var target = m.parentId ? side2.querySelector('[data-thread="' + m.parentId + '"]') : log;
      if (m.parentId) bumpReplies(m.parentId);
      if (!target || target.querySelector('[data-id="' + m.id + '"]')) return;
      var stick = target.scrollHeight - target.scrollTop - target.clientHeight < 80;
      target.appendChild(render(m, c));
      if (stick) target.scrollTop = target.scrollHeight;
      if (!m.parentId) markRead(c.id);
      if (m.author.kind === 'user') delete typingBy[m.author.id];
    }

    function rows(id) {
      return root.querySelectorAll('[data-id="' + id + '"]');
    }

    function bumpReplies(parentId) {
      var found = rows(parentId);
      for (var i = 0; i < found.length; i++) {
        var m = found[i]._message;
        if (!m || m.parentId) continue;
        m.replyCount = (m.replyCount || 0) + 1;
        var link = found[i].querySelector('.thread-link');
        if (link) {
          link.textContent = m.replyCount + (m.replyCount === 1 ? ' reply' : ' replies');
          link.hidden = false;
        }
      }
    }

    function replace(m, update) {
      var found = rows(m.id || m);
      for (var i = 0; i < found.length; i++) {
        var next = update(found[i]._message);
        if (!next) continue;
        var c = find(next.channelId) || find(selected);
        found[i].parentNode.replaceChild(render(next, c), found[i]);
      }
    }

    function handle(channel, payload, sender) {
      if (!payload) return;
      if (channel === 'typing') {
        // The hub names the sender by subject id, dashed; members carry it undashed.
        sender = sender ? String(sender).replace(/-/g, '') : null;
        var who = sender && people[sender] ? people[sender] : null;
        if (!who || (me && me.inbox === sender)) return;
        if (payload.stop) delete typingBy[sender];
        else typingBy[sender] = { name: who, at: Date.now() };
        renderTyping();
        return;
      }
      switch (payload.kind) {
        case 'message':
          place(payload.message);
          break;
        case 'message.updated':
          replace(payload.message.id, function (old) {
            var next = payload.message;
            next.reactions = old.reactions;
            next.replyCount = old.replyCount;
            return next;
          });
          break;
        case 'message.deleted':
          replace(payload.messageId, function (old) {
            old.deleted = true;
            old.body = null;
            old.attachments = [];
            return old;
          });
          break;
        case 'reaction':
          replace(payload.messageId, function (old) {
            var list = old.reactions || [];
            var mine = me && payload.participantId === me.id;
            var hit = null;
            for (var i = 0; i < list.length; i++) if (list[i].emoji === payload.emoji) hit = list[i];
            if (!hit && payload.on) list.push(hit = { emoji: payload.emoji, count: 0, mine: false });
            if (!hit) return null;
            hit.count += payload.on ? 1 : -1;
            if (mine) hit.mine = payload.on;
            old.reactions = list.filter(function (r) { return r.count > 0; });
            return old;
          });
          break;
        case 'member.joined':
        case 'member.left':
        case 'member.updated':
          if (payload.channelId === selected) loadMembers(find(selected));
          break;
        case 'channel.added':
          if (!find(payload.channel.id)) {
            channels.push(payload.channel);
            renderSidebar();
          }
          break;
        case 'channel.updated': {
          var c = find(payload.channel.id);
          if (c) {
            var keep = { joined: c.joined, role: c.role, unread: c.unread };
            Object.assign(c, payload.channel, keep);
            if (c.id === selected) open(c.id);
            else renderSidebar();
          }
          break;
        }
        case 'channel.removed':
          channels = channels.filter(function (x) { return x.id !== payload.channelId; });
          if (selected === payload.channelId) {
            selected = null;
            if (channels.length) open(channels[0].id);
            else log.textContent = '';
          }
          renderSidebar();
          break;
        case 'banned':
          if (me) me.bannedUntil = payload.until;
          say('A moderator closed writing to you' + (payload.reason ? ': ' + payload.reason : '.'));
          if (selected) open(selected);
          break;
      }
    }

    function renderTyping() {
      var names = [];
      var now = Date.now();
      for (var k in typingBy) {
        if (now - typingBy[k].at > 6000) delete typingBy[k];
        else names.push(typingBy[k].name);
      }
      typingLine.textContent = names.length === 0 ? '' : names.length === 1 ? names[0] + ' is typing…' : names.slice(0, 3).join(', ') + ' are typing…';
    }

    function typing() {
      if (!selected || !settings.presence || !me || me.kind !== 'user') return;
      var now = Date.now();
      if (now - lastTyping < 3000) return;
      lastTyping = now;
      invoke('Publish', ['typing', selected.replace(/-/g, ''), {}]);
    }

    function publishTyping(stop) {
      if (stop && lastTyping && selected && settings.presence && me && me.kind === 'user') {
        lastTyping = 0;
        invoke('Publish', ['typing', selected.replace(/-/g, ''), { stop: true }]);
      }
    }

    var nextId = 1;
    function invoke(target, args) {
      if (socket && socket.readyState === 1) {
        socket.send(JSON.stringify({ type: 1, invocationId: String(nextId++), target: target, arguments: args }) + RS);
      }
    }

    function subscribe(channel, key) {
      var name = channel + '/' + key;
      if (subscribed[name]) return;
      if (channel === 'room' && Object.keys(subscribed).length >= 45) return;
      subscribed[name] = true;
      invoke('Subscribe', [channel, key]);
    }

    function unsubscribeTyping(id) {
      var name = 'typing/' + id.replace(/-/g, '');
      if (!subscribed[name]) return;
      delete subscribed[name];
      invoke('Unsubscribe', ['typing', id.replace(/-/g, '')]);
    }

    /** A public channel's room: the selected one, and every one joined (for unread counts). */
    function subscribeChannel(c) {
      if (c.kind === 'public') subscribe('room', c.id.replace(/-/g, ''));
    }

    function connect() {
      if (closed) return;
      visitorToken().then(function (token) {
        if (closed) return;
        var url = base.replace(/^http/, 'ws') + '/hub/ws?instance=' + encodeURIComponent(app) + (token ? '&access_token=' + encodeURIComponent(token) : '');
        var ws = new WebSocket(url);
        socket = ws;
        ws.onopen = function () {
          ws.send(JSON.stringify({ protocol: 'json', version: 1 }) + RS);
          retry = 0;
          var again = subscribed;
          subscribed = {};
          if (me && me.inbox) subscribe('inbox', me.inbox);
          for (var name in again) {
            var at = name.indexOf('/');
            subscribe(name.slice(0, at), name.slice(at + 1));
          }
        };
        ws.onmessage = function (e) {
          var frames = String(e.data).split(RS);
          for (var i = 0; i < frames.length; i++) {
            if (!frames[i]) continue;
            var m;
            try { m = JSON.parse(frames[i]); } catch (err) { continue; }
            if (m.type === 6) ws.send(JSON.stringify({ type: 6 }) + RS);
            if (m.type === 1 && m.target === 'message' && m.arguments) handle(m.arguments[0], m.arguments[2], m.arguments[3]);
          }
        };
        ws.onclose = function () {
          if (closed || socket !== ws || !host.isConnected) return;
          setTimeout(function () {
            if (socket !== ws) return;
            // Missed events while away: reload what is open.
            connect();
            refresh();
          }, BACKOFF[Math.min(retry++, BACKOFF.length - 1)]);
        };
      });
    }

    function refresh() {
      return call('GET', '/channels').then(function (list) {
        channels = list || [];
        channels.forEach(function (c) { if (c.joined) subscribeChannel(c); });
        renderSidebar();
        if (selected && find(selected)) open(selected);
      }, fail);
    }

    // --- start ----------------------------------------------------------------------------------

    function start() {
      call('GET', '/me').then(function (r) {
        settings = r.app;
        me = r.me;
        if (!me && store(GUEST_KEY)) store(GUEST_KEY, null);
        return call('GET', '/channels');
      }).then(function (list) {
        channels = list || [];
        if (!channels.length) {
          say(me ? 'There are no channels yet.' : settings.guests === 'off' ? 'Sign in to join the chat.' : 'There are no channels open to guests yet.');
        }
        channels.forEach(function (c) { if (c.joined) subscribeChannel(c); });
        renderSidebar();
        var first = null;
        for (var i = 0; i < channels.length; i++) {
          if (startChannel && channels[i].name.toLowerCase() === startChannel) first = channels[i];
        }
        first = first || channels[0];
        if (first) open(first.id);
        connect();
        if (settings.presence && me) {
          var ping = function () {
            if (document.visibilityState !== 'hidden') call('POST', '/presence').catch(function () { /* offline */ });
          };
          ping();
          beat = setInterval(ping, 30000);
        }
      }).catch(fail);
    }

    current = function () {
      closed = true;
      clearInterval(beat);
      if (socket) socket.close();
      socket = null;
    };
    start();
  }

  function hostsForApp() {
    var all = document.querySelectorAll('[data-dcms-chat]');
    var mine = [];
    for (var i = 0; i < all.length; i++) {
      var slug = all[i].getAttribute('data-instance');
      if (!slug || slug === app) mine.push(all[i]);
    }
    return mine;
  }

  function start() {
    var hosts = hostsForApp();
    for (var i = 0; i < hosts.length; i++) {
      if (hosts[i].getAttribute('data-dcms-mounted') === 'true') return;
    }
    if (hosts.length === 0) {
      if (!byHand) return;
      var host = document.createElement('div');
      host.setAttribute('data-dcms-chat', '');
      host.setAttribute('data-instance', app);
      host.setAttribute('data-layout', 'bubble');
      document.body.appendChild(host);
      hosts = [host];
    }
    // One client per app: two would hold two sockets and double every heartbeat.
    mount(hosts[0]);
  }

  // The Mode D component calls this again when it places a new host (a page change in the app).
  (window.dcmsChat = window.dcmsChat || {})[app] = start;

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
  else start();
})
