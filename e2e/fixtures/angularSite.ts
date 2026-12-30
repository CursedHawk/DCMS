import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import type { MockApi } from './api';

export const SITE = '77777777-7777-7777-7777-777777777777';
const PACKAGES = join(import.meta.dirname, '../../packages');

/** The starter as a new site holds it (SiteTemplates.cs), with the sample tenant's API client. */
export function starter(): Record<string, string> {
  const files: Record<string, string> = {};
  const add = (from: string, to = '') => {
    const root = join(PACKAGES, from);
    const walk = (path: string) => {
      if (statSync(path).isDirectory()) readdirSync(path).forEach((name) => walk(join(path, name)));
      else files[join(to, relative(root, path))] = readFileSync(path, 'utf8');
    };
    walk(root);
  };
  const react = 'site-template-react';
  add('site-template-angular/template');
  add(`${react}/shared/src/api`, 'src/api');
  add(`${react}/shared/src/styles`, 'src/styles');
  for (const file of ['src/dcms/analytics.ts', 'src/dcms/access-core.ts', 'src/lib/api.ts']) files[file] = readFileSync(join(PACKAGES, react, 'shared', file), 'utf8');
  for (const file of ['src/lib/content.ts', 'src/site.ts', 'src/styles.css']) files[file] = readFileSync(join(PACKAGES, react, 'templates/content', file), 'utf8');
  files['src/api/manifest.json'] = JSON.stringify({ fingerprint: 'fp', files: [] });
  return files;
}

export function serveAngular(api: MockApi, files: Record<string, string>, site: Record<string, unknown> = {}) {
  const item = { id: 'a1', slug: 'first-post', data: { title: 'First post', summary: 'Hello', body: '<p>Body text</p>' }, publishedAt: '2026-12-01T10:00:00Z' };
  api
    .on('GET', '/api/admin/sites/:id', { id: SITE, name: 'Shop', renderMode: 'ReactApp', activeBuildId: null, builds: [], environmentKey: SITE, ...site })
    .on('GET', '/api/admin/sites/:id/ide', { branch: 'main', baseSha: 'abc1234', version: 1, files, hashes: Object.fromEntries(Object.keys(files).map((p) => [p, `h-${p}`])) })
    .on('PATCH', '/api/admin/sites/:id/ide/files', { version: 2, hashes: {} })
    .on('POST', '/api/admin/sites/:id/packages/installed', { packages: installed(files) })
    .on('GET', '/api/admin/sites/:id/git/changes', [])
    .on('GET', '/api/admin/sites/:id/git/branches', [{ name: 'main', isDefault: true }])
    .on('GET', '/api/admin/sites/:id/git/history', [])
    .on('GET', '/api/admin/sites/:id/builds', [])
    .on('GET', '/api/admin/ai/conversations', [])
    .on('GET', '/api/admin/sites/:id/preview/api/:instance/:type', { items: [item], page: 1, pageSize: 3, totalCount: 1 })
    .on('GET', '/api/admin/sites/:id/preview/api/:instance/:type/:slug', item)
    .on('GET', '/api/admin/sites/:id/preview/api/analytics/status', { enabled: false })
    .on('GET', '/api/admin/sites/:id/preview/api/ga/config', {})
    .on('GET', '/api/admin/api-fingerprint', { fingerprint: 'fp' });
}

/** What the server answers: the locked packages a browser can use, the site's own first. */
function installed(files: Record<string, string>) {
  const { packages } = JSON.parse(files['package-lock.json']) as { packages: Record<string, { version: string; resolved: string; integrity: string; dev?: boolean }> };
  const own = Object.keys((JSON.parse(files['package.json']) as { dependencies: object }).dependencies);
  return Object.entries(packages)
    .filter(([path, p]) => path && !p.dev)
    .map(([path, p]) => ({ path, name: path.replace(/^.*node_modules\//, ''), version: p.version, resolved: p.resolved, integrity: p.integrity }))
    .sort((a, b) => Number(own.includes(b.name)) - Number(own.includes(a.name)));
}
