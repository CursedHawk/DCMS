/**
 * Which version of a package an import means, in a preview built without node_modules (ADR 0051):
 * the lockfile's, found the way Node finds a folder, then package.json's, then the platform's palette.
 */

export const CDN = 'https://esm.sh';

/** Base package name of a bare specifier ("react-dom/client" -> "react-dom"). */
export function basePackage(spec: string): string {
  const parts = spec.split('/');
  return spec.startsWith('@') ? parts.slice(0, 2).join('/') : parts[0];
}

export function dependenciesOf(files: Readonly<Record<string, string>>, sections = ['dependencies']): Record<string, string> {
  try {
    const manifest = JSON.parse(files['package.json'] ?? '{}') as Record<string, Record<string, unknown> | undefined>;
    return Object.fromEntries(
      sections.flatMap((s) => Object.entries(manifest[s] ?? {})).filter((e): e is [string, string] => typeof e[1] === 'string'),
    );
  } catch {
    // An unreadable package.json is the build's to report.
    return {};
  }
}

/** Install path -> version, from package-lock.json; null without a readable one. */
export function lockedPackages(files: Readonly<Record<string, string>>): Record<string, string> | null {
  try {
    const lock = JSON.parse(files['package-lock.json'] ?? 'null') as { packages?: Record<string, { version?: string; name?: string }> } | null;
    if (!lock?.packages) return null;
    return Object.fromEntries(Object.entries(lock.packages).flatMap(([path, p]) => (path && p.version ? [[path, p.version]] : [])));
  } catch {
    return null;
  }
}

/** The versions a site without a lock previews with: its own, then the palette's for what it does not name. */
export function siteVersions(files: Readonly<Record<string, string>>, palette: Record<string, string>): Record<string, string> {
  const own = Object.entries(dependenciesOf(files)).filter(([, v]) => /^[\^~]?\d+(\.\d+){0,2}(-[\w.]+)?$/.test(v));
  return { ...palette, ...Object.fromEntries(own) };
}

/** Where Node would find <c>name</c> for a file of the package installed at <c>from</c> ('' is the site). */
export function lockPathOf(locked: Record<string, string>, name: string, from: string): string | null {
  for (let at = from; ; ) {
    const path = `${at ? `${at}/` : ''}node_modules/${name}`;
    if (path in locked) return path;
    if (!at) return null;
    // Up one package: 'node_modules/a/node_modules/b' -> 'node_modules/a' -> ''.
    const cut = at.lastIndexOf('node_modules/');
    at = cut <= 0 ? '' : at.slice(0, cut - 1);
  }
}

/** With a lock, every dependency stays an import of its own ('*'), to be found in the lock in turn. */
export function lockedUrl(spec: string, version: string): string {
  const base = basePackage(spec);
  return `${CDN}/*${base}@${version}${spec.slice(base.length)}`;
}

/** Without one, esm.sh chooses the dependencies' versions; only React is kept single. */
export function unlockedUrl(spec: string, versions: Record<string, string>): string {
  const base = basePackage(spec);
  const version = versions[base] ? `@${versions[base]}` : '';
  const external = base === 'react' ? '' : base === 'react-dom' ? '?external=react' : '?external=react,react-dom';
  return `${CDN}/${base}${version}${spec.slice(base.length)}${external}`;
}

/** The declared packages that have no declarations: their imports are `any` rather than an error. */
export function untyped(files: Readonly<Record<string, string>>, types: Readonly<Record<string, string>>, paletteModules: readonly string[]): string[] {
  const typed = new Set<string>();
  for (const path of Object.keys(types)) {
    const name = /^node_modules\/((?:@[^/]+\/)?[^/]+)\/.*\.d\.[cm]?ts$/.exec(path)?.[1];
    if (!name) continue;
    typed.add(name);
    // @types/scope__name describes @scope/name.
    if (name.startsWith('@types/')) typed.add(name.slice(7).replace(/^(.+)__/, '@$1/'));
  }
  const declared = Object.keys(dependenciesOf(files, ['dependencies', 'devDependencies']));
  // Without a lock nothing says what is installed, so the platform's palette counts as well.
  const names = files['package-lock.json'] ? declared : [...paletteModules, ...declared];
  return [...new Set(names)].filter((n) => !typed.has(n) && n !== 'react' && n !== 'react-dom' && !n.startsWith('@types/'));
}
