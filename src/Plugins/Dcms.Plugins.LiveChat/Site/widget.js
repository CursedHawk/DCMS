/*
 * Live Chat widget (#679), served by the Live Chat plugin at /api/{app}/widget.js.
 *
 * The plugin appends the call: `(app, defaults)` — the app's slug and the heading, greeting and
 * assistant name set in its settings — so one file serves every app, and every site mode (Mode A
 * pages, Mode B/D React sites, a hand-written page) gets fixes with a deploy, not a rebuild.
 *
 * It mounts on every `<div data-dcms-live-chat data-instance="{app}">` of the page, or on one it
 * adds itself when there is none. Writes are plain requests to the app's routes
 * (`/api/{app}/chat/conversations[/{id}/messages]`); replies arrive on the app's WebSockets channel
 * `conversation/{id}` at `/hub/ws?instance={app}`, spoken in SignalR's JSON protocol directly.
 *
 * Customising, all optional, on the host element:
 *   data-layout         bubble (a launcher in a corner) | inline (the panel in the page)
 *   data-position       right | left                 (bubble)
 *   data-open           present (not "false"): open on load (bubble)
 *   data-heading, data-greeting, data-launcher-label, data-placeholder
 *   data-theme          light | dark | auto
 *   data-accent         a colour; or set --dcms-live-chat-accent in CSS
 *   data-height         inline panel height in px
 * CSS custom properties (inherited into the shadow root): --dcms-live-chat-accent,
 * -accent-text, -surface, -text, -muted, -radius, -font, -shadow. The site theme's
 * --dcms-color-brand and --dcms-font-body are the defaults. Parts for ::part(): launcher, panel,
 * header, log, message, visitor, reply, form, input, send.
 */
// eslint-disable-next-line @typescript-eslint/no-unused-expressions -- the plugin appends the call, per app.
(function (app, defaults) {
  'use strict';
  if (!app || typeof document === 'undefined' || !('attachShadow' in Element.prototype)) return;

  var RS = '\u001e';
  var STORAGE_KEY = 'dcms.chat.conversation.' + app;
  var BACKOFF = [1000, 2000, 5000, 10000, 30000];
  var base = location.origin;
  var api = base + '/api/' + encodeURIComponent(app) + '/chat/conversations';
  // Loaded by a builder (hydrate.js, the Mode D component) or by a hand-written <script> tag.
  var loader = document.currentScript;
  var byHand = !(loader && loader.hasAttribute('data-dcms-loader'));
  // The mounted widget's teardown: a site that swaps pages without reloading mounts a new host.
  var current = null;

  var CSS =
    ':host{all:initial;font-family:var(--dcms-live-chat-font,var(--dcms-font-body,system-ui,sans-serif));' +
    '--a:var(--dcms-live-chat-accent,var(--dcms-color-brand,#2563eb));--at:var(--dcms-live-chat-accent-text,#fff);' +
    '--s:var(--dcms-live-chat-surface,#fff);--t:var(--dcms-live-chat-text,#0f172a);--m:var(--dcms-live-chat-muted,#f1f5f9);' +
    '--r:var(--dcms-live-chat-radius,14px);--sh:var(--dcms-live-chat-shadow,0 12px 32px rgba(15,23,42,.18));--b:rgba(15,23,42,.12)}' +
    ':host([data-theme=dark]){--s:var(--dcms-live-chat-surface,#0f172a);--t:var(--dcms-live-chat-text,#f1f5f9);--m:var(--dcms-live-chat-muted,#1e293b);--b:rgba(241,245,249,.14)}' +
    '@media (prefers-color-scheme:dark){:host([data-theme=auto]){--s:var(--dcms-live-chat-surface,#0f172a);--t:var(--dcms-live-chat-text,#f1f5f9);--m:var(--dcms-live-chat-muted,#1e293b);--b:rgba(241,245,249,.14)}}' +
    '*{box-sizing:border-box}' +
    '.launcher{position:fixed;bottom:20px;z-index:2147483000;display:flex;align-items:center;gap:8px;min-width:56px;height:56px;padding:0 18px;border:0;border-radius:28px;background:var(--a);color:var(--at);font:inherit;font-size:15px;font-weight:600;box-shadow:var(--sh);cursor:pointer}' +
    '.launcher svg{width:24px;height:24px;flex:none}.launcher:focus-visible,.send:focus-visible,.close:focus-visible{outline:3px solid var(--a);outline-offset:3px}' +
    '.right{right:20px}.left{left:20px}' +
    '.panel{display:flex;flex-direction:column;background:var(--s);color:var(--t);border:1px solid var(--b);border-radius:var(--r);overflow:hidden}' +
    '.floating{position:fixed;bottom:88px;z-index:2147483000;width:min(360px,calc(100vw - 32px));height:min(520px,calc(100vh - 120px));box-shadow:var(--sh)}' +
    '.inline{width:100%;height:var(--h,480px)}' +
    '.panel[hidden]{display:none}' +
    '.header{display:flex;align-items:center;justify-content:space-between;gap:8px;padding:12px 14px;background:var(--a);color:var(--at);font-weight:600;font-size:15px}' +
    '.close{border:0;background:transparent;color:inherit;font-size:20px;line-height:1;cursor:pointer;padding:2px 6px;border-radius:6px}' +
    '.log{flex:1;overflow-y:auto;padding:12px;display:flex;flex-direction:column;gap:6px}' +
    '.message{max-width:80%;padding:8px 12px;border-radius:12px;font-size:14px;line-height:1.4;white-space:pre-wrap;overflow-wrap:anywhere}' +
    '.reply{align-self:flex-start;background:var(--m);color:var(--t)}' +
    '.visitor{align-self:flex-end;background:var(--a);color:var(--at)}' +
    '.typing{letter-spacing:3px}' +
    '.notice{align-self:center;font-size:12px;opacity:.7;padding:4px 0}' +
    '.form{display:flex;gap:8px;padding:10px;border-top:1px solid var(--b)}' +
    '.input{flex:1;min-width:0;border:1px solid var(--b);border-radius:10px;padding:8px 10px;font:inherit;font-size:14px;background:var(--s);color:var(--t)}' +
    '.send{border:0;border-radius:10px;padding:8px 14px;background:var(--a);color:var(--at);font:inherit;font-size:14px;font-weight:600;cursor:pointer}' +
    '.send:disabled{opacity:.6;cursor:default}' +
    '@media (prefers-reduced-motion:no-preference){.launcher{transition:transform .15s}.launcher:hover{transform:translateY(-2px)}}';

  var ICON =
    '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' +
    '<path d="M21 12a8 8 0 0 1-11.6 7.1L4 20l1.1-4.4A8 8 0 1 1 21 12z"/></svg>';

  function attr(host, name, fallback) {
    var v = host.getAttribute(name);
    return v === null || v === '' ? fallback : v;
  }

  function el(tag, cls, text) {
    var n = document.createElement(tag);
    if (cls) {
      n.className = cls;
      n.setAttribute('part', cls.split(' ').join(' '));
    }
    if (text !== undefined) n.textContent = text;
    return n;
  }

  function mount(host) {
    if (host.shadowRoot || host.getAttribute('data-dcms-mounted') === 'true') return;
    host.setAttribute('data-dcms-mounted', 'true');
    if (current) current();
    var closed = false;

    var layout = attr(host, 'data-layout', 'bubble') === 'inline' ? 'inline' : 'bubble';
    var side = attr(host, 'data-position', 'right') === 'left' ? 'left' : 'right';
    var heading = attr(host, 'data-heading', defaults.heading || 'Chat with us');
    var greeting = attr(host, 'data-greeting', defaults.greeting || 'Hi! How can we help?');
    var label = attr(host, 'data-launcher-label', heading);
    var placeholder = attr(host, 'data-placeholder', 'Type a message…');
    var theme = attr(host, 'data-theme', 'light');
    if (theme !== 'dark' && theme !== 'auto') theme = 'light';
    host.setAttribute('data-theme', theme);
    var accent = attr(host, 'data-accent', '');
    if (accent) host.style.setProperty('--dcms-live-chat-accent', accent);
    var height = Number.parseInt(attr(host, 'data-height', ''), 10);

    var root = host.attachShadow({ mode: 'open' });
    var style = document.createElement('style');
    style.textContent = CSS;
    root.appendChild(style);

    var panelId = 'dcms-live-chat-' + app;
    var panel = el('div', 'panel ' + (layout === 'inline' ? 'inline' : 'floating ' + side));
    panel.id = panelId;
    panel.setAttribute('role', layout === 'inline' ? 'region' : 'dialog');
    panel.setAttribute('aria-label', heading);
    if (layout === 'inline' && height > 0) panel.style.setProperty('--h', Math.min(Math.max(height, 240), 1200) + 'px');

    var header = el('div', 'header');
    header.appendChild(el('span', '', heading));
    var launcher = null;
    if (layout === 'bubble') {
      var close = el('button', 'close', '×');
      close.type = 'button';
      close.setAttribute('aria-label', 'Close chat');
      header.appendChild(close);
      close.addEventListener('click', function () { setOpen(false); launcher.focus(); });
    }
    panel.appendChild(header);

    var log = el('div', 'log');
    log.setAttribute('role', 'log');
    log.setAttribute('aria-live', 'polite');
    log.appendChild(el('div', 'message reply', greeting));
    panel.appendChild(log);

    var form = el('form', 'form');
    var input = el('input', 'input');
    input.type = 'text';
    input.maxLength = 8000;
    input.placeholder = placeholder;
    input.setAttribute('aria-label', placeholder);
    input.autocomplete = 'off';
    var send = el('button', 'send', 'Send');
    send.type = 'submit';
    form.appendChild(input);
    form.appendChild(send);
    panel.appendChild(form);

    if (layout === 'bubble') {
      launcher = el('button', 'launcher ' + side);
      launcher.type = 'button';
      launcher.innerHTML = ICON;
      launcher.appendChild(el('span', '', label));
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
      if (open) input.focus();
    }
    // A checkbox trait writes the attribute bare or as "true"; only an explicit "false" means closed.
    if (launcher) setOpen(host.hasAttribute('data-open') && host.getAttribute('data-open') !== 'false');

    // --- conversation -------------------------------------------------------------------------

    var conversationId = null;
    try { conversationId = localStorage.getItem(STORAGE_KEY); } catch (e) { /* private mode */ }
    var socket = null;
    var retry = 0;
    var seen = {};
    var typingTimer = null;
    // Once a person from the team answers, the assistant stays quiet: no dots promising it.
    var human = false;

    function remember(id) {
      conversationId = id;
      try {
        if (id) localStorage.setItem(STORAGE_KEY, id);
        else localStorage.removeItem(STORAGE_KEY);
      } catch (e) { /* private mode */ }
    }

    function hideTyping() {
      clearTimeout(typingTimer);
      var dots = log.querySelector('.typing');
      if (dots) dots.parentNode.removeChild(dots);
    }

    function showTyping() {
      if (log.querySelector('.typing')) return;
      log.appendChild(el('div', 'message reply typing', '…'));
      log.scrollTop = log.scrollHeight;
      // No reply (no AI configured, or a person will answer later): never leave the dots hanging.
      clearTimeout(typingTimer);
      typingTimer = setTimeout(hideTyping, 30000);
    }

    function show(m) {
      if (!m || !m.body) return;
      if (m.id) {
        if (seen[m.id]) return;
        seen[m.id] = true;
      }
      var mine = m.sender === 'Visitor';
      if (!mine) hideTyping();
      if (m.sender === 'Agent') human = true;
      var bubble = el('div', 'message ' + (mine ? 'visitor' : 'reply'), m.body);
      if (!mine) bubble.title = m.sender === 'Bot' ? (defaults.botName || 'Assistant') : 'Team';
      log.appendChild(bubble);
      log.scrollTop = log.scrollHeight;
    }

    function notice(text) {
      log.appendChild(el('div', 'notice', text));
      log.scrollTop = log.scrollHeight;
    }

    function forget() {
      remember(null);
      human = false;
      if (socket) socket.close();
      socket = null;
      hideTyping();
    }

    function listen(id) {
      if (socket) socket.close();
      var ws = new WebSocket(base.replace(/^http/, 'ws') + '/hub/ws?instance=' + encodeURIComponent(app));
      socket = ws;
      ws.onopen = function () {
        ws.send(JSON.stringify({ protocol: 'json', version: 1 }) + RS);
        ws.send(JSON.stringify({ type: 1, invocationId: '1', target: 'Subscribe', arguments: ['conversation', id.replace(/-/g, '')] }) + RS);
        retry = 0;
      };
      ws.onmessage = function (e) {
        var frames = String(e.data).split(RS);
        for (var i = 0; i < frames.length; i++) {
          if (!frames[i]) continue;
          var m = JSON.parse(frames[i]);
          if (m.type === 6) ws.send(JSON.stringify({ type: 6 }) + RS);
          if (m.type !== 1 || m.target !== 'message' || !m.arguments) continue;
          var payload = m.arguments[2];
          if (payload && payload.kind === 'message') show(payload);
          if (payload && payload.kind === 'closed') {
            forget();
            notice('This conversation was closed. Write again to start a new one.');
          }
        }
      };
      ws.onclose = function () {
        if (closed || socket !== ws || !conversationId || !host.isConnected) return;
        setTimeout(function () {
          if (conversationId && socket === ws) listen(conversationId);
        }, BACKOFF[Math.min(retry++, BACKOFF.length - 1)]);
      };
    }

    function post(url, body) {
      return fetch(url, {
        method: 'POST',
        credentials: 'include',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify(body),
      });
    }

    function ensureConversation() {
      if (conversationId) return Promise.resolve(conversationId);
      return post(api, { visitorName: null }).then(function (res) {
        if (!res.ok) throw new Error(res.status === 429 ? 'busy' : 'failed');
        return res.json().then(function (c) {
          remember(c.id);
          listen(c.id);
          return c.id;
        });
      });
    }

    function submit(body, retried) {
      return ensureConversation()
        .then(function (id) { return post(api + '/' + id + '/messages', { body: body }); })
        .then(function (res) {
          if (res.status === 404 && !retried) {
            // Closed or gone: open a new conversation and send it there.
            forget();
            return submit(body, true);
          }
          if (res.status === 429) throw new Error('busy');
          if (!res.ok) throw new Error('failed');
          return res.json().then(function (m) {
            show(m);
            input.value = '';
            if (!human) showTyping();
          });
        });
    }

    form.addEventListener('submit', function (e) {
      e.preventDefault();
      var body = input.value.trim();
      if (!body || send.disabled) return;
      send.disabled = true;
      submit(body, false)
        .catch(function (err) {
          notice(err && err.message === 'busy'
            ? 'You are sending messages too quickly. Please wait a moment.'
            : 'The message could not be sent. Check your connection and try again.');
        })
        .then(function () { send.disabled = false; });
    });

    current = function () {
      closed = true;
      hideTyping();
      if (socket) socket.close();
      socket = null;
    };

    // A returning visitor: replay the conversation, then follow it.
    if (conversationId) {
      var id = conversationId;
      fetch(api + '/' + id + '/messages', { credentials: 'include' })
        .then(function (res) {
          if (res.status === 404) return forget();
          if (!res.ok) return;
          return res.json().then(function (messages) {
            for (var i = 0; i < messages.length; i++) show(messages[i]);
            listen(id);
          });
        })
        .catch(function () { /* offline: the next message retries */ });
    }
  }

  function hostsForApp() {
    var all = document.querySelectorAll('[data-dcms-live-chat]');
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
      // Loaded by hand without a host element: a bubble in the corner.
      var host = document.createElement('div');
      host.setAttribute('data-dcms-live-chat', '');
      host.setAttribute('data-instance', app);
      document.body.appendChild(host);
      hosts = [host];
    }
    // One widget per app: two would hold two sockets on one conversation.
    mount(hosts[0]);
  }

  // The Mode D component calls this again when it places a new host (a page change in the app).
  (window.dcmsLiveChat = window.dcmsLiveChat || {})[app] = start;

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
  else start();
})
