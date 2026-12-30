import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { streamAssistantTurn } from './client';

vi.mock('../../../auth', () => ({ renewSilently: vi.fn(async () => false) }));
vi.mock('../../../tenants', () => ({ adminHeaders: async () => ({}) }));

const event = (data: Record<string, unknown>) => `data: ${JSON.stringify(data)}\n\n`;
const says = (text: string) =>
  event({ type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } }) +
  event({ type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text } });
const END = event({ type: 'message_delta', delta: { stop_reason: 'end_turn' } });

/** An answer that sends `body`, then ends or, with `cut`, loses its connection. */
function answer(body: string, cut = false): Response {
  let sent = false;
  return new Response(
    new ReadableStream({
      pull(c) {
        if (!sent) c.enqueue(new TextEncoder().encode(body));
        else if (cut) c.error(new TypeError('network error'));
        else c.close();
        sent = true;
      },
    }),
  );
}
const refusal = (status: number, body: object) => new Response(JSON.stringify(body), { status });

const fetchMock = vi.fn<typeof fetch>();
const keys = () => fetchMock.mock.calls.map(([, init]) => (init?.headers as Record<string, string>)['Idempotency-Key']);

function turn(signal = new AbortController().signal) {
  let shown = '';
  const retries: number[] = [];
  const result = streamAssistantTurn(
    {},
    {
      onText: (d) => (shown += d),
      onRetry: ({ attempt }) => {
        shown = '';
        retries.push(attempt);
      },
    },
    signal,
  );
  result.catch(() => undefined);
  return { result, retries, shown: () => shown };
}

describe('a model call whose connection drops', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubGlobal('fetch', fetchMock.mockReset());
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('is made again: unreachable, a server error, cut with an error, cut without one', async () => {
    fetchMock
      .mockRejectedValueOnce(new TypeError('Failed to fetch'))
      .mockResolvedValueOnce(refusal(502, {}))
      .mockResolvedValueOnce(answer(says('Hal'), true))
      .mockResolvedValueOnce(answer(says('Hel')))
      .mockResolvedValueOnce(answer(says('Hello') + END));
    const t = turn();
    await vi.runAllTimersAsync();

    expect((await t.result).content).toEqual([{ type: 'text', text: 'Hello' }]);
    expect(t.shown()).toBe('Hello');
    expect(t.retries).toEqual([1, 2, 3, 4]);
    // The old key would be answered with the response that was cut.
    expect(new Set(keys()).size).toBe(5);
  });

  it('gives up after the last wait, with what the server said', async () => {
    fetchMock.mockImplementation(async () => refusal(502, { message: 'The gateway is down.' }));
    const t = turn();
    await vi.runAllTimersAsync();
    await expect(t.result).rejects.toThrow('The gateway is down.');
    expect(fetchMock).toHaveBeenCalledTimes(5);
  });

  it.each([
    [400, { message: 'No such model.' }],
    [402, { error: 'no_api_key' }],
    [429, { error: 'budget_exhausted' }],
  ])('is not repeated when it was refused (%i)', async (status, body) => {
    fetchMock.mockImplementation(async () => refusal(status, body));
    const t = turn();
    await vi.runAllTimersAsync();
    await expect(t.result).rejects.toThrow();
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('stops at once when the person stops it during a wait', async () => {
    fetchMock.mockRejectedValue(new TypeError('Failed to fetch'));
    const stop = new AbortController();
    const t = turn(stop.signal);
    await vi.advanceTimersByTimeAsync(10);
    stop.abort();
    await expect(t.result).rejects.toMatchObject({ name: 'AbortError' });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});
