import { api } from '../../../lib/api';
import { untyped } from '../preview/packages';
import { AMBIENT_EXTRA, AMBIENT_PATH, palette, type PaletteLib } from './paletteLibs';

type Files = Readonly<Record<string, string>>;

const byLock = new Map<string, Promise<Record<string, string>>>();

/** The locked packages' declarations, by path under node_modules; asked once per lockfile. */
function packageTypes(siteId: string | undefined, files: Files): Promise<Record<string, string>> {
  const lock = files['package-lock.json'];
  if (!lock || !siteId) return Promise.resolve({});
  const known = byLock.get(lock);
  if (known) return known;
  const asked = api
    .post<{ files: Record<string, string> }>(`/admin/sites/${siteId}/packages/types`, {
      files: { 'package.json': files['package.json'] ?? '{}', 'package-lock.json': lock },
    })
    .then((r) => r.files);
  // A few megabytes each: the last few locks are the ones somebody switches between.
  if (byLock.size >= 3) byLock.delete(byLock.keys().next().value!);
  byLock.set(lock, asked);
  asked.catch(() => byLock.delete(lock));
  return asked;
}

/**
 * What a React site is type-checked against (ADR 0051): React's own types, its packages' at the
 * locked versions, and `any` for the packages that publish none. The editor and an agent's checks
 * use the same list. Without a `siteId` (a Functions repository) its packages are `any`. TypeScript prefers a `declare module` to a real file, so a package never has both.
 */
export async function siteTypeLibs(siteId: string | undefined, files: Files): Promise<PaletteLib[]> {
  const [{ libs, ambientModules }, types] = await Promise.all([
    palette(),
    // Without them the packages are `any`, as before they were asked for.
    packageTypes(siteId, files).catch((): Record<string, string> => ({})),
  ]);
  const stubs = untyped(files, types, ambientModules).map((m) => `declare module '${m}';\ndeclare module '${m}/*';`);
  return [
    ...libs,
    { path: AMBIENT_PATH, content: stubs.join('\n') + AMBIENT_EXTRA },
    ...Object.entries(types).map(([path, content]) => ({ path: `file:///${path}`, content })),
  ];
}
