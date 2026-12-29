import { beforeEach, describe, expect, it, vi } from 'vitest';
import { packagesIn, previewOf } from './approval';
import { PACKAGE_TOOLS } from './packageTools';

const post = vi.hoisted(() => vi.fn());
vi.mock('../../../lib/api', () => ({ api: { post, get: vi.fn() } }));

const change = PACKAGE_TOOLS.find((t) => t.name === 'change_packages')!;
const MANIFEST = '{\n  "name": "site",\n  "version": "1.0.0",\n  "dependencies": {\n    "react": "19.2.7"\n  }\n}\n';

function context(files: Record<string, string>) {
  const written: string[] = [];
  const write = (path: string) => (written.push(path), { content: '', paths: [path] });
  return { written, ctx: { siteId: 's1', files: () => files, tx: { create: write, replaceRange: write } } as never };
}

describe('change_packages', () => {
  beforeEach(() => post.mockReset());

  it('asks first, and writes both files through the run', async () => {
    post.mockResolvedValue({
      files: { 'package.json': MANIFEST.replace('"react"', '"swiper": "14.5.0",\n    "react"'), 'package-lock.json': '{}' },
      advisories: [
        { name: 'swiper', version: '14.5.0', severity: 'high', title: 'Bad', url: 'https://a/1', malware: false, dev: false },
        { name: 'vite', version: '6.0.0', severity: 'high', title: 'Dev server', url: 'https://a/2', malware: false, dev: true },
      ],
    });
    const { ctx, written } = context({ 'package.json': MANIFEST });
    const out = await change.run({ changes: [{ name: 'swiper', version: '' }, { nonsense: true }] }, ctx);

    expect(change.risk).toBe('dangerous');
    expect(post).toHaveBeenCalledWith('/admin/sites/s1/packages', { files: { 'package.json': MANIFEST }, changes: [{ name: 'swiper' }] });
    expect(written).toEqual(['package.json', 'package-lock.json']);
    expect(out.content).toContain('swiper 14.5.0');
    expect(out.content).toContain('high: swiper@14.5.0');
    expect(out.content).not.toContain('Dev server');
  });

  it('does not take silence from npm for a clean answer', async () => {
    post.mockResolvedValue({ files: {}, advisories: null });
    expect((await change.run({ changes: [{ name: 'swiper' }] }, context({}).ctx)).content).toContain('not checked');
  });
});

describe('what the approval card asks npm about', () => {
  const files = { 'package.json': MANIFEST };
  const names = (call: { name: string; input: Record<string, unknown> }) =>
    packagesIn({ id: '1', ...call }, previewOf({ id: '1', ...call }, files), files).map((p) => p.name);

  it('is every package a call brings in, by tool or by hand', () => {
    expect(names({ name: 'change_packages', input: { changes: [{ name: 'a' }, { name: 'b', remove: true }] } })).toEqual(['a']);
    const text = '  "version": "1.0.1",\n  "dependencies": {\n    "react": "19.2.7",\n    "@s/x": "^2.0.0"';
    expect(names({ name: 'edit_file', input: { path: 'package.json', old_text: 'x', new_text: text } })).toEqual(['@s/x']);
    expect(names({ name: 'edit_file', input: { path: 'src/a.ts', old_text: 'x', new_text: text } })).toEqual([]);
  });
});
