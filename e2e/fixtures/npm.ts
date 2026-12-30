import type { Page } from '@playwright/test';
import { npmPackage } from '../../apps/admin/src/features/ide/packages/testArchive';

/** Stands in for registry.npmjs.org, which the editor reads packages from; answers what the server would call installed. */
export async function serveNpm(page: Page, packages: { name: string; version: string; files: Record<string, string> }[]) {
  const answers = new Map<string, Buffer | string>();
  const installed = packages.map(({ name, version, files }) => {
    const made = npmPackage(name, version, files);
    const { resolved: tarball, integrity } = made.installed;
    answers.set(tarball, made.archive);
    answers.set(`https://registry.npmjs.org/${encodeURIComponent(name)}/${version}`, JSON.stringify({ ...JSON.parse(files['package.json'] ?? '{}'), name, version, dist: { tarball, integrity } }));
    return made.installed;
  });
  await page.route('https://registry.npmjs.org/**', (route, request) => {
    const body = answers.get(request.url());
    return route.fulfill({ status: body === undefined ? 404 : 200, headers: { 'access-control-allow-origin': '*' }, body: body ?? '' });
  });
  return installed;
}
