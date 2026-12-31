import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  attachPreview,
  BRIDGE_SCRIPT,
  clearPreviewMessages,
  previewAttached,
  previewGo,
  previewMessages,
  queryPreview,
  resetBridge,
} from './previewBridge';

beforeEach(resetBridge);

/** Deliver a message to the bridge the way the iframe would. */
function fromFrame(data: unknown) {
  window.dispatchEvent(new MessageEvent('message', { data }));
}

describe('attachment', () => {
  it('reports nothing attached by default', () => {
    expect(previewAttached()).toBe(false);
  });

  it('attaches and detaches', () => {
    const off = attachPreview({ postMessage: vi.fn() } as unknown as Window);
    expect(previewAttached()).toBe(true);
    off();
    expect(previewAttached()).toBe(false);
  });

  it('clears buffered messages on attach', () => {
    // A rebuild produces a new document; errors from the previous version of the code would
    // send the agent to fix something it has already fixed.
    attachPreview({ postMessage: vi.fn() } as unknown as Window);
    fromFrame({ __dcms: 'preview', kind: 'error', text: 'old' });
    expect(previewMessages()).toHaveLength(1);

    attachPreview({ postMessage: vi.fn() } as unknown as Window);
    expect(previewMessages()).toHaveLength(0);
  });
});

describe('message capture', () => {
  beforeEach(() => attachPreview({ postMessage: vi.fn() } as unknown as Window));

  it('collects errors, warnings, exceptions and network failures', () => {
    fromFrame({ __dcms: 'preview', kind: 'error', text: 'boom' });
    fromFrame({ __dcms: 'preview', kind: 'warn', text: 'careful' });
    fromFrame({ __dcms: 'preview', kind: 'network', text: '404 /api/x' });
    expect(previewMessages().map((m) => m.kind)).toEqual(['error', 'warn', 'network']);
  });

  it('ignores messages that are not the bridge protocol', () => {
    // The page may talk to other things; only the bridge's own envelope counts.
    fromFrame({ type: 'webpackHotUpdate' });
    fromFrame('a string');
    fromFrame(null);
    expect(previewMessages()).toHaveLength(0);
  });

  it('keeps the newest when a page floods the buffer', () => {
    for (let i = 0; i < 150; i++) {
      fromFrame({ __dcms: 'preview', kind: 'error', text: `e${i}` });
    }
    const messages = previewMessages();
    expect(messages).toHaveLength(100);
    expect(messages.at(-1)?.text).toBe('e149');
  });

  it('can be cleared explicitly', () => {
    fromFrame({ __dcms: 'preview', kind: 'error', text: 'x' });
    clearPreviewMessages();
    expect(previewMessages()).toHaveLength(0);
  });
});

describe('queries', () => {
  it('returns null when nothing is attached', async () => {
    await expect(queryPreview('dom')).resolves.toBeNull();
  });

  it('posts a query and resolves with the reply', async () => {
    const postMessage = vi.fn((msg: { id: number }) => {
      fromFrame({ __dcms: 'reply', id: msg.id, text: '<div>hi</div>' });
    });
    attachPreview({ postMessage } as unknown as Window);

    await expect(queryPreview('dom', '#root')).resolves.toBe('<div>hi</div>');
    expect(postMessage).toHaveBeenCalledWith(
      expect.objectContaining({ __dcms: 'query', op: 'dom', selector: '#root' }),
      '*',
    );
  });

  it('times out rather than waiting on a page that never answers', async () => {
    // A page stuck in a render loop does not service messages.
    vi.useFakeTimers();
    attachPreview({ postMessage: vi.fn() } as unknown as Window);
    const pending = queryPreview('dom', undefined, 100);
    await vi.advanceTimersByTimeAsync(150);
    await expect(pending).resolves.toBeNull();
    vi.useRealTimers();
  });

  it('matches replies to their own request', async () => {
    const postMessage = vi.fn((msg: { id: number; selector?: string }) => {
      fromFrame({ __dcms: 'reply', id: msg.id, text: `answer:${msg.selector}` });
    });
    attachPreview({ postMessage } as unknown as Window);

    const [a, b] = await Promise.all([queryPreview('dom', '.a'), queryPreview('dom', '.b')]);
    expect(a).toBe('answer:.a');
    expect(b).toBe('answer:.b');
  });
});

describe('api proxy', () => {
  it('replays a preview request through the injected proxy and replies to the frame', async () => {
    const postMessage = vi.fn();
    const proxy = vi.fn(async () => ({
      status: 200,
      statusText: 'OK',
      headers: { 'content-type': 'application/json' },
      body: '{"items":[]}',
    }));
    attachPreview({ postMessage } as unknown as Window, proxy);

    fromFrame({
      __dcms: 'proxy-fetch',
      id: 7,
      url: '/api/admin/sites/abc/preview/api/blog/posts',
      method: 'GET',
      headers: {},
      body: null,
    });
    // Let the proxy promise settle.
    await Promise.resolve();
    await Promise.resolve();

    expect(proxy).toHaveBeenCalledWith(
      expect.objectContaining({ url: '/api/admin/sites/abc/preview/api/blog/posts', method: 'GET' }),
    );
    expect(postMessage).toHaveBeenCalledWith(
      expect.objectContaining({ __dcms: 'proxy-reply', id: 7, status: 200, body: '{"items":[]}' }),
      '*',
    );
  });

  it('answers with a proxy error rather than hanging when the proxy rejects', async () => {
    const postMessage = vi.fn();
    const proxy = vi.fn(async () => {
      throw new Error('boom');
    });
    attachPreview({ postMessage } as unknown as Window, proxy);

    fromFrame({ __dcms: 'proxy-fetch', id: 3, url: '/api/x', method: 'GET', headers: {}, body: null });
    await Promise.resolve();
    await Promise.resolve();

    expect(postMessage).toHaveBeenCalledWith(
      expect.objectContaining({ __dcms: 'proxy-reply', id: 3, status: 0 }),
      '*',
    );
  });

  it('ignores a proxy-fetch that does not come from the attached frame', async () => {
    // Finding: without this, any other frame or script that can postMessage to the admin window
    // could trigger an authenticated API call. The bridge pins traffic to the attached iframe.
    const frame = { postMessage: vi.fn() } as unknown as Window;
    const proxy = vi.fn(async () => ({ status: 200, statusText: 'OK', headers: {}, body: '' }));
    attachPreview(frame, proxy);

    const evt = new MessageEvent('message', {
      data: {
        __dcms: 'proxy-fetch',
        id: 9,
        url: '/api/admin/sites/abc/preview/api/x',
        method: 'GET',
        headers: {},
        body: null,
      },
    });
    // A source that is not the attached frame — a different window entirely.
    Object.defineProperty(evt, 'source', { value: { postMessage: vi.fn() }, configurable: true });
    window.dispatchEvent(evt);
    await Promise.resolve();
    await Promise.resolve();

    expect(proxy).not.toHaveBeenCalled();
  });

  it('services a proxy-fetch whose source is the attached frame', async () => {
    const frame = { postMessage: vi.fn() } as unknown as Window;
    const proxy = vi.fn(async () => ({ status: 200, statusText: 'OK', headers: {}, body: 'ok' }));
    attachPreview(frame, proxy);

    const evt = new MessageEvent('message', {
      data: { __dcms: 'proxy-fetch', id: 4, url: '/api/x', method: 'GET', headers: {}, body: null },
    });
    Object.defineProperty(evt, 'source', { value: frame, configurable: true });
    window.dispatchEvent(evt);
    await Promise.resolve();
    await Promise.resolve();

    expect(proxy).toHaveBeenCalledOnce();
  });

  it('ignores a proxy-fetch when no proxy is wired', () => {
    const postMessage = vi.fn();
    attachPreview({ postMessage } as unknown as Window);
    // No proxy passed: the message must be a no-op, not a throw or a reply.
    expect(() =>
      fromFrame({ __dcms: 'proxy-fetch', id: 1, url: '/api/x', method: 'GET' }),
    ).not.toThrow();
    expect(postMessage).not.toHaveBeenCalled();
  });
});

describe('injected script', () => {
  it('is syntactically valid JavaScript', () => {
    /*
     * The script ships as a string inside an inline <script>, so a syntax error in it is
     * completely silent — the preview still renders and every preview tool simply never
     * receives anything. Parsing it here is the only cheap way to catch that.
     *
     * `new Function` is a deliberate exception to the usual prohibition, and safe in this one
     * place: BRIDGE_SCRIPT is a module-level string literal with no interpolation and no
     * untrusted input, and this is a test file that never runs in the app. It is used to PARSE,
     * not to execute — the returned function is discarded.
     */
    expect(() => new Function(BRIDGE_SCRIPT)).not.toThrow();
  });

  it('captures the handlers the tools depend on', () => {
    for (const hook of ['console', 'error', 'unhandledrejection', 'fetch', 'message']) {
      expect(BRIDGE_SCRIPT).toContain(hook);
    }
  });

  it('speaks the API proxy protocol', () => {
    // The opaque-origin preview reaches the API only by asking the parent; a rename on either
    // side of this envelope silently breaks live data with no error anywhere.
    expect(BRIDGE_SCRIPT).toContain('proxy-fetch');
    expect(BRIDGE_SCRIPT).toContain('proxy-reply');
  });

  it('does not forward console.log', () => {
    // A React app in development is chatty; a debug line the author left in is not a signal
    // worth paying for.
    expect(BRIDGE_SCRIPT).not.toMatch(/wrap\('log'/);
  });
});

describe('edge navigation', () => {
  it("hands the site's sign-in and sign-out to the parent, from the attached frame only", () => {
    const frame = { postMessage: vi.fn() } as unknown as Window;
    const onEdgeNav = vi.fn();
    attachPreview(frame, undefined, onEdgeNav);

    fromFrame({ __dcms: 'edge-nav', url: '/.edge/site/signin?returnUrl=%2Fportal' });
    expect(onEdgeNav).toHaveBeenCalledWith('/.edge/site/signin?returnUrl=%2Fportal');

    // Another window cannot make the console open popups.
    window.dispatchEvent(new MessageEvent('message', { data: { __dcms: 'edge-nav', url: '/.edge/site/signout' }, source: window }));
    expect(onEdgeNav).toHaveBeenCalledTimes(1);
  });

  it('is asked for by the injected script, for links and for the runtime', () => {
    expect(BRIDGE_SCRIPT).toContain("__dcms: 'edge-nav'");
    expect(BRIDGE_SCRIPT).toContain('window.__dcmsPreviewLeave');
    expect(BRIDGE_SCRIPT).toContain("u.indexOf('/.edge/site/') === 0");
  });
});

describe('lent storage', () => {
  it('hears what the page keeps (the signed-in visitor), from the attached frame only', () => {
    const onStore = vi.fn();
    attachPreview({ postMessage: vi.fn() } as unknown as Window, undefined, undefined, undefined, onStore);

    fromFrame({ __dcms: 'preview-store', key: 'dcms.visitor', value: '{"instance":"members"}' });
    fromFrame({ __dcms: 'preview-store', key: 'dcms.visitor', value: null });
    fromFrame({ __dcms: 'preview-store', key: 'dcms.visitor', value: 42 });
    expect(onStore.mock.calls).toEqual([
      ['dcms.visitor', '{"instance":"members"}'],
      ['dcms.visitor', null],
    ]);

    window.dispatchEvent(new MessageEvent('message', { data: { __dcms: 'preview-store', key: 'x', value: 'y' }, source: window }));
    expect(onStore).toHaveBeenCalledTimes(2);
  });

  it('is lent to the page by the injected script, seeded from the document', () => {
    expect(BRIDGE_SCRIPT).toContain('window.__dcmsPreviewStorage');
    expect(BRIDGE_SCRIPT).toContain('window.__dcmsPreviewStore');
    expect(BRIDGE_SCRIPT).toContain("__dcms: 'preview-store'");
  });
});

describe('storage for the site itself', () => {
  function page(seed: Record<string, string>) {
    const sent: unknown[] = [];
    const win = { __dcmsPreviewStore: seed, addEventListener: () => {}, fetch: () => {} } as unknown as { localStorage: Storage; sessionStorage: Storage };
    // As in a frame without an origin.
    for (const name of ['localStorage', 'sessionStorage']) Object.defineProperty(win, name, { configurable: true, get: () => { throw new DOMException('sandboxed', 'SecurityError'); } });
    // The script as the page runs it.
    new Function('window', 'parent', 'document', 'console', BRIDGE_SCRIPT)(win, { postMessage: (m: unknown) => sent.push(m) }, document, { error() {}, warn() {} });
    return { win, sent };
  }

  it('has cookies, where the frame has none', () => {
    vi.spyOn(document, 'cookie', 'get').mockImplementation(() => { throw new DOMException('sandboxed', 'SecurityError'); });
    try {
      page({});
      expect(document.cookie).toBe('');
      document.cookie = 'theme=dark; path=/; max-age=60';
      document.cookie = 'token=a=b';
      expect(document.cookie).toBe('theme=dark; token=a=b');
      document.cookie = 'theme=; max-age=0';
      document.cookie = 'token=; expires=Thu, 01 Jan 1970 00:00:00 GMT';
      expect(document.cookie).toBe('');
    } finally {
      Reflect.deleteProperty(document, 'cookie');
      vi.restoreAllMocks();
    }
  });

  it('behaves as storage does, and is kept by the console', () => {
    const { win, sent } = page({ 'dcms.visitor': 'x', 'localStorage:old': '1' });
    const { localStorage } = win;
    expect(localStorage.getItem('old')).toBe('1');
    localStorage.setItem('n', 5 as unknown as string);
    localStorage.jwtToken = 'abc';
    expect([localStorage.getItem('n'), localStorage.jwtToken, localStorage.nothing, localStorage.getItem('nothing')]).toEqual(['5', 'abc', undefined, null]);
    expect(Object.keys(localStorage)).toEqual(['old', 'n', 'jwtToken']);
    expect([localStorage.length, localStorage.key(0), 'n' in localStorage]).toEqual([3, 'old', true]);
    expect(sent).toContainEqual({ __dcms: 'preview-store', key: 'localStorage:jwtToken', value: 'abc' });
    expect(win.sessionStorage.length).toBe(0);
    delete localStorage.jwtToken;
    localStorage.clear();
    expect(localStorage.length).toBe(0);
    // The signed-in visitor is not the site's to clear.
    expect(sent).not.toContainEqual(expect.objectContaining({ key: 'dcms.visitor' }));
  });
});

describe('address bar', () => {
  it('hears where the app has gone, and sends it back, forward or to a typed path', () => {
    const postMessage = vi.fn();
    const onNav = vi.fn();
    attachPreview({ postMessage } as unknown as Window, undefined, undefined, onNav);

    fromFrame({ __dcms: 'preview-nav', path: '/events/summer?tab=1' });
    expect(onNav).toHaveBeenCalledWith('/events/summer?tab=1');

    previewGo('/about');
    previewGo(-1);
    expect(postMessage).toHaveBeenCalledWith({ __dcms: 'preview-go', to: '/about' }, '*');
    expect(postMessage).toHaveBeenCalledWith({ __dcms: 'preview-go', to: -1 }, '*');
  });

  it('only follows a preview-go to a path of the site itself', () => {
    // The injected script refuses anything that is not a path or a step through history.
    expect(BRIDGE_SCRIPT).toContain("data.to.charAt(0) === '/'");
  });
});
