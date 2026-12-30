import { beforeEach, describe, expect, it, vi } from 'vitest';
import { afterEach } from 'vitest';
import { api, ApiError } from '../../lib/api';
import { streamAssistantTurn } from '../ide/agent/client';
import { queryClient } from '../../lib/queryClient';
import { requestSiteChange, sendToSite } from './host';
import { agentPolicyKey } from './policy';
import { answerSite, configureSite, resetAgentHost, sessionOf, setAgentPermissions, stopSite, useAgentHost } from './hostStore';

vi.mock('../ide/agent/client', async (original) => ({
  ...(await original<typeof import('../ide/agent/client')>()),
  streamAssistantTurn: vi.fn(),
}));
vi.mock('../../lib/api', async (original) => ({
  ...(await original<typeof import('../../lib/api')>()),
  api: { get: vi.fn(), post: vi.fn(), put: vi.fn(), patch: vi.fn(), del: vi.fn(), upload: vi.fn() },
}));

/**
 * The agent host (ADR 0033): site agents that outlive their page, one per site.
 *
 * <p>Before it, the HrSite conversation had two loops on one transcript — a panel remounted
 * while the first was still running — and nothing in the console showed either.</p>
 */

/** Model turns released one at a time, so a test can hold a run open. */
function gatedModel() {
  const gates: (() => void)[] = [];
  vi.mocked(streamAssistantTurn).mockImplementation(
    () =>
      new Promise((resolve) => {
        gates.push(() => resolve({ content: [{ type: 'text', text: 'done' }], stopReason: 'end_turn' } as never));
      }),
  );
  return {
    pending: () => gates.length,
    release: () => gates.shift()?.(),
  };
}

// Bounded by time, not by a count of ticks: on the coverage-instrumented CI runner a run took
// longer than 200 ticks to reach the model, and the run left behind then fed the next test's model.
const until = (check: () => boolean) => vi.waitFor(() => expect(check()).toBe(true), { timeout: 10_000, interval: 5 });

beforeEach(() => {
  vi.clearAllMocks();
  resetAgentHost();
  queryClient.removeQueries({ queryKey: agentPolicyKey });
  let seq = 0;
  vi.mocked(api.get).mockImplementation(async (path: string) => {
    if (path.endsWith('/ide')) return { branch: 'main', baseSha: null, version: 1, files: { 'src/App.tsx': 'x' }, hashes: {} } as never;
    if (path === '/admin/sites/static-site') return { name: 'Docs', renderMode: 'StaticFiles' } as never;
    if (path.startsWith('/admin/sites/')) return { name: 'HR portal', renderMode: 'ReactApp' } as never;
    return {} as never;
  });
  vi.mocked(api.post).mockImplementation(async (path: string) => {
    if (path.endsWith('/messages')) return { messageCount: ++seq, lastSeq: ++seq } as never;
    return { id: `conv-${++seq}` } as never;
  });
  vi.mocked(api.put).mockResolvedValue({} as never);
  vi.mocked(api.del).mockResolvedValue(undefined as never);
});

describe('agent host', () => {
  it('shows an answer once when its connection dropped half way', async () => {
    vi.mocked(streamAssistantTurn).mockImplementationOnce(async (_body, handlers) => {
      handlers.onThinking?.('Hm');
      handlers.onText?.('Hal');
      handlers.onRetry?.({ attempt: 1, of: 4, because: 'The connection was lost.' });
      handlers.onText?.('Hello');
      return { content: [{ type: 'text', text: 'Hello' }], stopReason: 'end_turn', usage: null, model: null };
    });
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'hi');
    await until(() => sessionOf('site-a')?.outcome != null);

    const shown = sessionOf('site-a')!.entries.filter((e) => ['assistant', 'thinking', 'retry'].includes(e.kind));
    expect(shown).toMatchObject([{ kind: 'retry', attempt: 1, of: 4 }, { kind: 'assistant', text: 'Hello' }]);
  });

  it('runs one agent per site: a second request waits for the first', async () => {
    const model = gatedModel();
    configureSite('site-a', { kind: 'react' });

    sendToSite('site-a', 'first');
    await until(() => model.pending() === 1);
    sendToSite('site-a', 'second');

    expect(sessionOf('site-a')?.queue.map((q) => q.task)).toEqual(['second']);
    expect(model.pending()).toBe(1);

    model.release();
    await until(() => model.pending() === 1 && sessionOf('site-a')?.task === 'second');
    model.release();
    await until(() => sessionOf('site-a')?.running === false);
  });

  it('runs agents on different sites at the same time', async () => {
    const model = gatedModel();
    configureSite('site-a', { kind: 'react' });
    configureSite('site-b', { kind: 'react' });

    sendToSite('site-a', 'restyle');
    sendToSite('site-b', 'add a page');
    await until(() => model.pending() === 2);
    expect(sessionOf('site-a')?.running && sessionOf('site-b')?.running).toBe(true);

    model.release();
    model.release();
    await until(() => !sessionOf('site-a')?.running && !sessionOf('site-b')?.running);
  });

  it('keeps running with no panel mounted — nothing here is a component', async () => {
    const model = gatedModel();
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'work');
    await until(() => model.pending() === 1);
    model.release();
    await until(() => sessionOf('site-a')?.outcome === 'completed');
  });

  it('a stop clears what was queued, and says so to whoever asked', async () => {
    const model = gatedModel();
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'first');
    await until(() => model.pending() === 1);
    const request = await requestSiteChange({ siteId: 'site-a', task: 'later', requestedBy: 'chat-1' });
    expect(useAgentHost.getState().requests[request.id].status).toBe('queued');

    stopSite('site-a');
    expect(sessionOf('site-a')?.queue).toEqual([]);
    expect(useAgentHost.getState().requests[request.id].status).toBe('stopped');
    model.release();
  });

  it("hands the assistant's request to the site's agent in a conversation of its own", async () => {
    const model = gatedModel();
    const request = await requestSiteChange({ siteId: 'site-a', task: 'make the header blue', requestedBy: 'chat-1' });

    await until(() => model.pending() === 1);
    expect(sessionOf('site-a')).toMatchObject({ kind: 'react', siteName: 'HR portal', origin: 'delegated', requestedBy: 'chat-1' });
    const created = vi.mocked(api.post).mock.calls.find(([p]) => p === '/admin/ai/conversations');
    expect(created?.[1]).toMatchObject({ surface: 'ide', siteId: 'site-a', title: 'make the header blue' });

    model.release();
    await until(() => useAgentHost.getState().requests[request.id].status === 'completed');
    expect(useAgentHost.getState().requests[request.id].summary).toBe('done');
  });

  it('refuses a site no agent can edit', async () => {
    await expect(requestSiteChange({ siteId: 'static-site', task: 'x', requestedBy: null })).rejects.toThrow(/no site agent/);
  });

  it('asks before the tab closes, only while something runs', async () => {
    const closing = () => {
      const event = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(event);
      return event.defaultPrevented;
    };
    expect(closing()).toBe(false);

    const model = gatedModel();
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'work');
    await until(() => model.pending() === 1);
    expect(closing()).toBe(true);

    model.release();
    await until(() => sessionOf('site-a')?.running === false);
    expect(closing()).toBe(false);
  });


  it('waits on its questions, and the model reads the answers', async () => {
    const ask = {
      type: 'tool_use',
      id: 'q1',
      name: 'ask_user',
      input: { questions: [{ question: 'Which layout?', options: [{ label: 'Cards' }, { label: 'List' }] }] },
    };
    const sent: unknown[] = [];
    vi.mocked(streamAssistantTurn)
      .mockImplementationOnce(async () => ({ content: [ask], stopReason: 'tool_use' }) as never)
      .mockImplementationOnce(async (request) => {
        sent.push(JSON.stringify(request));
        return { content: [{ type: 'text', text: 'Cards it is.' }], stopReason: 'end_turn' } as never;
      });
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'make a page');

    await until(() => sessionOf('site-a')?.question !== null && sessionOf('site-a')?.question !== undefined);
    expect(sessionOf('site-a')?.question?.questions[0].question).toBe('Which layout?');
    expect(sessionOf('site-a')?.running).toBe(true);

    answerSite('site-a', [{ selected: [], other: 'A masonry grid' }]);
    await until(() => sessionOf('site-a')?.outcome === 'completed');
    expect(sessionOf('site-a')?.question).toBeNull();
    expect(sent[0]).toContain('their own answer: \\"A masonry grid\\"');
  });

  it('a stop answers an open question, so the run can end', async () => {
    vi.mocked(streamAssistantTurn).mockImplementationOnce(
      async () =>
        ({
          content: [{ type: 'tool_use', id: 'q1', name: 'ask_user', input: { questions: [{ question: 'A or B?', options: [{ label: 'A' }, { label: 'B' }] }] } }],
          stopReason: 'tool_use',
        }) as never,
    );
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'something');
    await until(() => Boolean(sessionOf('site-a')?.question));

    stopSite('site-a');
    await until(() => sessionOf('site-a')?.running === false);
    expect(sessionOf('site-a')).toMatchObject({ question: null, outcome: 'stopped' });
  });

  it("follows the tenant's policy: its prompt and its turn limit", async () => {
    const base = vi.mocked(api.get).getMockImplementation()!;
    vi.mocked(api.get).mockImplementation(async (path: string) =>
      path === '/admin/ai/agent-policy'
        ? ({ maxTurns: 2, prompts: { 'site.react': 'You build{{site}} carefully. {{rules}}' } } as never)
        : base(path),
    );
    // A model that never stops calling tools: only the limit ends it.
    vi.mocked(streamAssistantTurn).mockImplementation(
      async () => ({ content: [{ type: 'tool_use', id: crypto.randomUUID(), name: 'nothing', input: {} }], stopReason: 'tool_use' }) as never,
    );
    configureSite('site-a', { kind: 'react', siteName: 'HR portal' });
    sendToSite('site-a', 'work forever');

    await until(() => sessionOf('site-a')?.outcome === 'paused');
    expect(streamAssistantTurn).toHaveBeenCalledTimes(2);
    const sent = vi.mocked(streamAssistantTurn).mock.calls[0][0].system as unknown;
    const system = typeof sent === 'string' ? sent : (sent as { text: string }[]).map((block) => block.text).join('');
    expect(system).toMatch(/^You build \("HR portal"\) carefully\. ## What is an instruction/);
  });

  it('compacts a long conversation into an archived summary and carries on from it (ADR 0034)', async () => {
    setAgentPermissions({ isSuperAdmin: false, permissions: ['ai:knowledge'] });
    const base = vi.mocked(api.get).getMockImplementation()!;
    vi.mocked(api.get).mockImplementation(async (path: string) =>
      path === '/admin/ai/agent-policy' ? ({ maxTurns: 10, compactAtTokens: 20_000, prompts: {} } as never) : base(path),
    );
    const requests: { messages: { role: string; content: unknown }[] }[] = [];
    vi.mocked(streamAssistantTurn).mockImplementation(async (body) => {
      requests.push(JSON.parse(JSON.stringify(body)));
      const last = JSON.stringify((body.messages as unknown[]).at(-1));
      if (last.includes('Do not call any tools')) {
        return {
          content: [{ type: 'text', text: '<summary>Read App.tsx.</summary><knowledge>[{"path":"decisions/hero","title":"Hero","description":"Cards","body":"B"}]</knowledge>' }],
          stopReason: 'end_turn',
          usage: null,
        } as never;
      }
      if (requests.length === 1) {
        return {
          content: [{ type: 'tool_use', id: 't1', name: 'read_file', input: { path: 'src/App.tsx' } }],
          stopReason: 'tool_use',
          usage: { inputTokens: 1_000, cacheReadTokens: 30_000, cacheCreationTokens: 0, outputTokens: 50 },
        } as never;
      }
      return { content: [{ type: 'text', text: 'Done.' }], stopReason: 'end_turn', usage: null } as never;
    });
    configureSite('site-a', { kind: 'react', siteName: 'HR portal' });
    sendToSite('site-a', 'restyle the hero');

    await until(() => sessionOf('site-a')?.outcome === 'completed');
    expect(requests).toHaveLength(3);
    // The continuation is all the third request carries.
    expect(requests[2].messages).toHaveLength(1);
    expect(JSON.stringify(requests[2].messages[0])).toContain('Read App.tsx.');

    // The compacted part and what was learnt in it went to the site's knowledge.
    const saves = vi.mocked(api.put).mock.calls.filter(([p]) => p === '/admin/ai/knowledge/entry').map(([, b]) => b as Record<string, unknown>);
    expect(saves.map((b) => b.path)).toEqual([expect.stringMatching(/^conversations\/.+\/part-1$/), 'decisions/hero']);
    expect(saves[0]).toMatchObject({ siteId: 'site-a', source: 'compaction', body: 'Read App.tsx.' });

    // The summary is stored as what it is, so a resume starts from it.
    const appended = vi.mocked(api.post).mock.calls
      .filter(([p]) => String(p).endsWith('/messages'))
      .flatMap(([, b]) => (b as { messages: { kind?: string }[] }).messages);
    expect(appended.filter((m) => m.kind === 'compaction')).toHaveLength(1);
    expect(sessionOf('site-a')?.entries.some((e) => e.kind === 'compaction' && !e.pending)).toBe(true);
    setAgentPermissions(undefined);
  });
});

/** Web Locks with real exclusivity, as two tabs of one browser see them. */
function installLocks(heldElsewhere: string[] = []) {
  const held = new Set<string>(heldElsewhere);
  Object.defineProperty(navigator, 'locks', {
    configurable: true,
    value: {
      request: async (name: string, _opts: unknown, callback: (lock: unknown) => Promise<unknown>) => {
        if (held.has(name)) return callback(null);
        held.add(name);
        try {
          return await callback({ name });
        } finally {
          held.delete(name);
        }
      },
    },
  });
}

describe('one agent per site across tabs and devices', () => {
  afterEach(() => {
    Object.defineProperty(navigator, 'locks', { configurable: true, value: undefined });
  });

  it('refuses when another tab of this browser holds the site', async () => {
    installLocks(['dcms-site-agent:site-a']);
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'work');

    await until(() => sessionOf('site-a')?.outcome === 'stopped');
    expect(sessionOf('site-a')?.running).toBe(false);
    expect(JSON.stringify(sessionOf('site-a')?.entries)).toMatch(/Another tab in this browser/);
    expect(streamAssistantTurn).not.toHaveBeenCalled();
  });

  it('still starts what was queued once the first run lets go of the lock', async () => {
    // The next task must not find the finishing run's own lock and refuse itself.
    installLocks();
    const model = gatedModel();
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'first');
    await until(() => model.pending() === 1);
    sendToSite('site-a', 'second');

    model.release();
    await until(() => model.pending() === 1 && sessionOf('site-a')?.task === 'second');
    model.release();
    await until(() => sessionOf('site-a')?.running === false);
    expect(JSON.stringify(sessionOf('site-a')?.entries)).not.toMatch(/Another tab/);
  });

  it('stops before the first model call when the server says another device has the site', async () => {
    vi.mocked(api.put).mockRejectedValueOnce(new ApiError(409, 'busy', { error: 'agent-busy' }));
    const request = await requestSiteChange({ siteId: 'site-a', task: 'make it blue', requestedBy: 'chat-1' });

    await until(() => useAgentHost.getState().requests[request.id].status === 'stopped');
    expect(streamAssistantTurn).not.toHaveBeenCalled();
    expect(useAgentHost.getState().requests[request.id].summary).toMatch(/another tab or on another device/);
    // The conversation it opened for nothing is taken away again.
    expect(api.del).toHaveBeenCalledWith(expect.stringMatching(/^\/admin\/ai\/conversations\/conv-/));
    expect(sessionOf('site-a')?.conversationId).toBeNull();
  });

  it('opens its run record as this tab, which is what the lease is held by', async () => {
    const model = gatedModel();
    configureSite('site-a', { kind: 'react' });
    sendToSite('site-a', 'work');
    await until(() => model.pending() === 1);

    const opening = vi.mocked(api.put).mock.calls.find(([path]) => String(path).includes('/runs/'));
    expect(opening?.[1]).toMatchObject({ task: 'work', clientId: expect.any(String) });
    model.release();
    await until(() => sessionOf('site-a')?.running === false);
  });
});
