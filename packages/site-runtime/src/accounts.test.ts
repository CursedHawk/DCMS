import { afterEach, expect, it } from 'vitest';
import { signOutVisitor, visitorToken } from './accounts';

const KEY = 'dcms.visitor';
const jwt = (exp: number) => `h.${btoa(JSON.stringify({ exp }))}.s`;
const session = (exp: number, refreshToken: string) => JSON.stringify({ instance: 'members', accessToken: jwt(exp), refreshToken });

function storage(value: string) {
  const kept = new Map([[KEY, value]]);
  (globalThis as { __dcmsPreviewStorage?: unknown }).__dcmsPreviewStorage = {
    get: (key: string) => kept.get(key) ?? null,
    set: (key: string, next: string | null) => (next === null ? kept.delete(key) : kept.set(key, next)),
  };
  return kept;
}

afterEach(() => {
  signOutVisitor();
  delete (globalThis as { __dcmsPreviewStorage?: unknown }).__dcmsPreviewStorage;
});

it('takes up the session another tab renewed when its own renewal is refused', async () => {
  const kept = storage(session(1, 'first'));
  const later = Math.floor(Date.now() / 1000) + 900;
  const token = await visitorToken(() => {
    kept.set(KEY, session(later, 'second'));
    return Promise.reject(new Error('401'));
  });
  expect(token).toBe(jwt(later));
  expect(kept.get(KEY)).toContain('second');
});

it('signs out when a renewal is refused and nobody else renewed', async () => {
  const kept = storage(session(1, 'first'));
  expect(await visitorToken(() => Promise.reject(new Error('401')))).toBeNull();
  expect(kept.has(KEY)).toBe(false);
});
