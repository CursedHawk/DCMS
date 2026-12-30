import { api } from '../../../lib/api';
import { isAngular } from '../../site-source/framework';
import { inReader, type InstalledPackage, type PackageTypes } from '../packages';
import { dependenciesOf, untyped } from '../preview/packages';
import { AMBIENT_EXTRA, AMBIENT_PATH, palette, type PaletteLib } from './paletteLibs';

type Files = Readonly<Record<string, string>>;

const asked = new Map<string, Promise<PackageTypes>>();

/** The packages' declarations, by path under node_modules: the locked versions, or without a lock those npm would pick. */
function packageTypes(siteId: string | undefined, files: Files): Promise<PackageTypes> {
  const manifest = files['package.json'];
  if (!manifest || !siteId) return Promise.resolve({ files: {}, missing: [], offline: false });
  const lock = files['package-lock.json'];
  const key = lock ?? JSON.stringify(dependenciesOf(files, ['dependencies', 'devDependencies']));
  const known = asked.get(key);
  if (known) return known;
  const types = api
    .post<{ packages: InstalledPackage[] }>(`/admin/sites/${siteId}/packages/installed`, {
      files: { 'package.json': manifest, ...(lock ? { 'package-lock.json': lock } : {}) },
    })
    .then(({ packages }) => inReader('readTypes', packages));
  // A few megabytes each: the last few are the ones somebody switches between.
  if (asked.size >= 3) asked.delete(asked.keys().next().value!);
  asked.set(key, types);
  types.then(({ offline }) => offline && asked.delete(key), () => asked.delete(key));
  return types;
}

/**
 * What a React site is type-checked against (ADR 0051): React's own types, its packages' at the
 * locked versions, and `any` for the packages that publish none. The editor and an agent's checks
 * use the same list. Without a `siteId` (a Functions repository) its packages are `any`. TypeScript prefers a `declare module` to a real file, so a package never has both.
 */
export async function siteTypeLibs(siteId: string | undefined, files: Files): Promise<PaletteLib[]> {
  const [{ libs, ambientModules }, { files: types, missing }] = await Promise.all([
    palette(),
    // Without them the packages are `any`, as before they were asked for.
    packageTypes(siteId, files).catch((): PackageTypes => ({ files: {}, missing: [], offline: true })),
  ]);
  // `missing` also names a second copy of a package whose first is here.
  const absent = missing.filter((name) => !Object.keys(types).some((path) => path.startsWith(`node_modules/${name}/`)));
  const stubs = [...new Set([...untyped(files, types, ambientModules), ...absent])].map((m) => `declare module '${m}';\ndeclare module '${m}/*';`);
  return [
    // React's own and Vite's: another framework's site has neither.
    ...(isAngular(files) ? [] : libs),
    { path: AMBIENT_PATH, content: AMBIENT_EXTRA + stubs.join('\n') },
    ...Object.entries(types).map(([path, content]) => ({ path: `file:///${path}`, content })),
  ];
}
