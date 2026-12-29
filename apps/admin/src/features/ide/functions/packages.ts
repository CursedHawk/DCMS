import { api } from '../../../lib/api';

export type Ecosystem = 'npm' | 'nuget';

export interface DeclaredPackage {
  ecosystem: Ecosystem;
  name: string;
  version: string;
}

/** What package.json's dependencies and Functions.csproj's PackageReferences declare (the SDK's own excepted). */
export function declaredPackages(files: Record<string, string>): DeclaredPackage[] {
  const found: DeclaredPackage[] = [];
  try {
    const deps = (JSON.parse(files['package.json'] ?? '{}') as { dependencies?: Record<string, string> }).dependencies ?? {};
    for (const [name, version] of Object.entries(deps)) found.push({ ecosystem: 'npm', name, version: String(version) });
  } catch {
    // Not JSON: the build says so.
  }
  const project = files['Functions.csproj'] ?? '';
  for (const m of project.matchAll(/<PackageReference\s+Include="([^"]+)"(?:\s+Version="([^"]*)")?/g)) {
    if (m[1].toLowerCase() !== 'dcms.functions.sdk') found.push({ ecosystem: 'nuget', name: m[1], version: m[2] ?? '' });
  }
  return found;
}

export interface FoundPackage {
  name: string;
  version: string;
  description?: string | null;
  /** Downloads in the last week (npm). */
  weekly?: number | null;
  /** When this version was published (npm). */
  published?: string | null;
  license?: string | null;
}

export interface PackageAdvisory {
  name: string;
  version: string;
  severity: string;
  title: string;
  url: string;
  malware: boolean;
  /** Only the build uses the package: no visitor receives it. */
  dev: boolean;
}

export interface PackageChange {
  name: string;
  version?: string;
  dev?: boolean;
  remove?: boolean;
}

/** The lockfile of a package manager the server cannot write for; it decides over package-lock.json. */
export function foreignLock(files: Readonly<Record<string, string>>): string | null {
  return ['pnpm-lock.yaml', 'yarn.lock'].find((f) => f in files) ?? null;
}

/** npm resolves the changes; the answer is the two files to put in the draft (ADR 0051). */
export function changeSitePackages(
  siteId: string,
  files: Readonly<Record<string, string>>,
  changes: PackageChange[],
): Promise<{ files: Record<string, string>; advisories: PackageAdvisory[] | null }> {
  const other = foreignLock(files);
  const sent: Record<string, string> = other ? { [other]: '' } : {};
  for (const f of ['package.json', 'package-lock.json']) if (f in files) sent[f] = files[f];
  return api.post(`/admin/sites/${siteId}/packages`, { files: sent, changes });
}

/** Null when npm's advisories could not be read, which is not the same as none. */
export async function packageAdvisories(siteId: string, lock: Record<string, string>): Promise<PackageAdvisory[] | null> {
  return (await api.post<{ advisories: PackageAdvisory[] | null }>(`/admin/sites/${siteId}/packages/advisories`, { files: lock })).advisories;
}
