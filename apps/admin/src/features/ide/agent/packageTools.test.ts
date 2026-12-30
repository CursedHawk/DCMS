import { beforeEach, describe, expect, it, vi } from 'vitest';
import { packagesIn, previewOf } from './approval';
import { IDE_TOOLS } from './workspaceTools';
import { functionsPackageTools, PACKAGE_TOOLS } from './packageTools';

const { post, get } = vi.hoisted(() => ({ post: vi.fn(), get: vi.fn() }));
vi.mock('../../../lib/api', () => ({ api: { post, get } }));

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

describe("the Functions agent's packages", () => {
  const FN = '/admin/plugins/fns/_functions';
  const tool = (name: string) => functionsPackageTools(FN).find((t) => t.name === name)!;
  beforeEach(() => (post.mockReset(), get.mockReset()));

  it('resolves each change on the last one, and writes the draft once', async () => {
    const one = MANIFEST.replace('"react"', '"zod": "^4.0.0",\n    "react"');
    const two = one.replace('"react"', '"ms": "^2.1.3",\n    "react"');
    post
      .mockResolvedValueOnce({ files: { 'package.json': one, 'package-lock.json': '1' }, advisories: [] })
      .mockResolvedValueOnce({ files: { 'package.json': two, 'package-lock.json': '2' }, advisories: null });
    const { ctx, written } = context({ 'package.json': MANIFEST, 'functions/a.ts': '' });
    const out = await tool('change_packages').run({ changes: [{ name: 'zod' }, { name: 'ms' }] }, ctx);

    expect(tool('change_packages').risk).toBe('dangerous');
    expect(post.mock.calls[0]).toEqual([`${FN}/packages`, { ecosystem: 'npm', name: 'zod', version: undefined, remove: false, files: { 'package.json': MANIFEST } }]);
    expect(post.mock.calls[1][1].files).toEqual({ 'package.json': one, 'package-lock.json': '1' });
    expect(written).toEqual(['package.json', 'package-lock.json']);
    expect(out.content).toContain('zod ^4.0.0\nms ^2.1.3');
    expect(out.content).toContain('not checked');
  });

  it('leaves the draft alone when one of them cannot be had', async () => {
    post.mockResolvedValueOnce({ files: { 'package.json': '{}' }, advisories: [] }).mockRejectedValueOnce(new Error('malware'));
    const { ctx, written } = context({});
    await expect(tool('change_packages').run({ changes: [{ name: 'a' }, { name: 'b' }] }, ctx)).rejects.toThrow('malware');
    expect(written).toEqual([]);
  });

  it('takes C# packages from NuGet, and asks its own app about npm ones', async () => {
    post.mockResolvedValue({ files: { 'Functions.csproj': '<PackageReference Include="Humanizer" Version="3.0.1" />', 'packages.lock.json': '{}' } });
    const { ctx, written } = context({ 'package.json': MANIFEST });
    const out = await tool('change_packages').run({ ecosystem: 'nuget', changes: [{ name: 'Humanizer' }] }, ctx);
    expect(post.mock.calls[0][1]).toMatchObject({ ecosystem: 'nuget', files: {} });
    expect(written).toEqual(['Functions.csproj', 'packages.lock.json']);
    expect(out.content).toBe('Humanizer 3.0.1');

    get.mockResolvedValueOnce([{ name: 'Humanizer', version: '3.0.1', description: 'Words' }]);
    expect((await tool('search_packages').run({ query: 'words', ecosystem: 'nuget' }, ctx)).content).toBe('Humanizer 3.0.1\n  Words');
    get.mockResolvedValueOnce({ name: 'ms', version: '2.1.3', peers: {}, advisories: [] });
    await tool('package_info').run({ name: 'ms' }, ctx);
    expect(get.mock.calls.map(([url]) => url)).toEqual([`${FN}/packages/search?ecosystem=nuget&q=words`, `${FN}/packages/info?name=ms&types=false`]);
  });
});

describe('what the approval card asks npm about', () => {
  const files = { 'package.json': MANIFEST };
  const names = (call: { name: string; input: Record<string, unknown> }, functions = false) =>
    packagesIn({ id: '1', ...call }, previewOf({ id: '1', ...call }, files), files, functions).map((p) => p.name);

  it('is every package a call brings in, by tool or by hand', () => {
    expect(names({ name: 'change_packages', input: { changes: [{ name: 'a' }, { name: 'b', remove: true }] } })).toEqual(['a']);
    // A site has no NuGet: saying so must not hide what npm knows of the package it adds.
    const nuget = { name: 'change_packages', input: { ecosystem: 'nuget', changes: [{ name: 'a' }] } };
    expect(names(nuget)).toEqual(['a']);
    expect(change.summarize!(nuget.input)).toContain('npm packages: a');
    expect(names(nuget, true)).toEqual([]);
    const text = '  "version": "1.0.1",\n  "dependencies": {\n    "react": "19.2.7",\n    "@s/x": "^2.0.0"';
    expect(names({ name: 'edit_file', input: { path: 'package.json', old_text: 'x', new_text: text } })).toEqual(['@s/x']);
    expect(names({ name: 'edit_file', input: { path: './package.json', old_text: 'x', new_text: text } })).toEqual(['@s/x']);
    expect(names({ name: 'edit_file', input: { path: 'src/a.ts', old_text: 'x', new_text: text } })).toEqual([]);
  });
});

describe('a hand edit of what the build installs', () => {
  const risk = (name: string, input: Record<string, unknown>) => IDE_TOOLS.find((t) => t.name === name)!.riskFor!(input);

  it.each(['package.json', '/package.json', './package.json', './/package.json', '.\\package.json', ' package.json', 'Functions.csproj', './packages.lock.json'])(
    'asks first, however the path is written (%j)',
    (path) => {
      expect(risk('edit_file', { path })).toBe('dangerous');
      expect(risk('create_file', { path })).toBe('dangerous');
      expect(risk('rename_file', { from: 'a.json', to: path })).toBe('dangerous');
    },
  );

  it('leaves other files alone', () => {
    expect(risk('edit_file', { path: 'src/package.json' })).toBe('safe');
  });
});
