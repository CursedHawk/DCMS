import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { during, startActivity, useActivities } from './activity';

const running = () => useActivities.getState().running.map(({ kind, done, total }) => ({ kind, done, total }));
beforeEach(() => void vi.useFakeTimers());
afterEach(() => void vi.useRealTimers());

it('shows what takes a while, with what it had to say meanwhile, until it is done', () => {
  const quick = startActivity('types');
  const slow = startActivity('packages');
  slow.update({ done: 1, total: 4 });
  vi.advanceTimersByTime(200);
  quick.done();
  vi.advanceTimersByTime(200);
  expect(running()).toEqual([{ kind: 'packages', done: 1, total: 4 }]);

  slow.update({ done: 2 });
  const now = startActivity('editor', 0);
  expect(running()).toEqual([{ kind: 'packages', done: 2, total: 4 }, { kind: 'editor' }]);
  slow.done();
  slow.done();
  slow.update({ done: 3 });
  expect(running()).toEqual([{ kind: 'editor' }]);
  now.done();
});

it('is over when the work fails, too', async () => {
  let fail = (_: Error) => {};
  const work = during('changing', new Promise((_, reject) => (fail = reject)));
  vi.advanceTimersByTime(400);
  expect(running()).toHaveLength(1);
  fail(new Error('no'));
  await expect(work).rejects.toThrow('no');
  expect(running()).toEqual([]);
});
