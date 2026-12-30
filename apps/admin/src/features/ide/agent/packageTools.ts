import { api } from '../../../lib/api';
import type { ToolSpec } from '../../agent/contracts';
import { changeSitePackages, foreignLock, type FoundPackage, type PackageAdvisory, type PackageChange } from '../functions/packages';
import { inReader, type InstalledPackage } from '../packages';
import { dependenciesOf } from '../preview/packages';
import type { CheckToolContext } from './checkTools';

/**
 * npm packages for the site agents (ADR 0051). Finding and reading about one is free; changing the
 * site's packages asks like any edit of package.json, because the build installs what it says.
 */

export interface PackageInfo {
  name: string;
  version: string;
  description?: string | null;
  license?: string | null;
  deprecated?: string | null;
  weekly?: number | null;
  published?: string | null;
  unpackedBytes?: number | null;
  peers: Record<string, string>;
  advisories?: PackageAdvisory[] | null;
  /** The archive its declarations are in, its own or its `@types`, and where they start. */
  declaredBy?: { package: InstalledPackage; entry?: string | null } | null;
}

const MAX_DECLARATIONS = 40_000;

export function packageInfo(siteId: string, name: string, version?: string): Promise<PackageInfo> {
  const query = new URLSearchParams({ name, types: 'false', ...(version ? { version } : {}) });
  return api.get<PackageInfo>(`/admin/sites/${siteId}/packages/info?${query}`);
}

/** Its declarations: the file asked for or the one they start at, and the names of the others. */
async function declarationLines({ declaredBy }: PackageInfo, file?: string): Promise<string[]> {
  if (!declaredBy) return ['It has no TypeScript declarations: imports of it are `any`.'];
  const { path: dir, name } = declaredBy.package;
  const { files, missing } = await inReader('readTypes', [declaredBy.package]);
  if (missing.length > 0) return [`The declarations of ${name} could not be read.`];
  const paths = Object.keys(files).map((p) => p.slice(dir.length + 1)).filter((p) => p !== 'package.json').sort();
  const chosen = (file ?? declaredBy.entry ?? 'index.d.ts').replace(/^[./]+/, '');
  const path = [chosen, `${chosen}.d.ts`, `${chosen}/index.d.ts`].find((p) => paths.includes(p));
  if (!path && file) throw new Error(`${name} has no declaration file ${file}.`);
  const text = path ? files[`${dir}/${path}`] : '';
  return [
    `Declarations: ${name}, ${path ?? 'no main file found'}`,
    text.length > MAX_DECLARATIONS ? `${text.slice(0, MAX_DECLARATIONS)}\n// … cut here: it is longer.` : text,
    `Declaration files: ${paths.slice(0, 60).join(', ')}`,
  ];
}

function advisoryLines(advisories: PackageAdvisory[] | null | undefined): string[] {
  if (!advisories) return ['Security advisories: npm did not answer, so this was not checked.'];
  const shown = advisories.filter((a) => a.malware || !a.dev);
  if (shown.length === 0) return ['Security advisories: none known.'];
  return ['Security advisories:', ...shown.slice(0, 15).map((a) => `- ${a.malware ? 'MALWARE' : a.severity}: ${a.name}@${a.version} — ${a.title} (${a.url})`)];
}

/** What the call asks for, dropping anything that names no package. */
export function changesOf(input: Record<string, unknown>): PackageChange[] {
  return (Array.isArray(input.changes) ? (input.changes as Record<string, unknown>[]) : [])
    .filter((c) => typeof c?.name === 'string' && c.name !== '')
    .map((c) => ({
      name: c.name as string,
      ...(typeof c.version === 'string' && c.version ? { version: c.version } : {}),
      ...(c.dev === true ? { dev: true } : {}),
      ...(c.remove === true ? { remove: true } : {}),
    }));
}

const list = (input: Record<string, unknown>) =>
  changesOf(input)
    .map((c) => `${c.remove ? 'remove ' : ''}${c.name}${c.version ? `@${c.version}` : ''}`)
    .join(', ');

export const PACKAGE_TOOLS: ToolSpec<CheckToolContext>[] = [
  {
    name: 'search_packages',
    description:
      'Search the npm registry. Returns name, latest version, weekly downloads, publish date and description. Use it before writing something a well-known package already does (a carousel, charts, a date picker, a map), and to check a package name instead of recalling it.',
    input_schema: {
      type: 'object',
      properties: { query: { type: 'string', description: 'Words or a package name, e.g. "react carousel".' } },
      required: ['query'],
      additionalProperties: false,
    },
    describe: (input) => `search npm for ${String(input.query ?? '')}`,
    untrustedSource: 'the npm registry, where anyone can publish',
    run: async (input, ctx) => {
      const found = await api.get<FoundPackage[]>(`/admin/sites/${ctx.siteId}/packages/search?q=${encodeURIComponent(String(input.query ?? ''))}`);
      if (found.length === 0) return { content: 'Nothing found.' };
      return {
        content: found
          .map((p) => `${p.name} ${p.version} — ${p.weekly ?? '?'} downloads/week, published ${p.published?.slice(0, 10) ?? '?'}, ${p.license ?? 'no licence given'}\n  ${p.description ?? ''}`)
          .join('\n'),
      };
    },
  },
  {
    name: 'package_info',
    description:
      'One npm package: version, licence, peer dependencies, deprecation, security advisories and its TypeScript declarations. Read the declarations before using a package whose API you are not certain of: they are the version you will get, your memory may not be. Pass `version` for the one the site has, and `file` for another of the listed declaration files.',
    input_schema: {
      type: 'object',
      properties: {
        name: { type: 'string' },
        version: { type: 'string', description: 'Exact version; the latest when omitted.' },
        file: { type: 'string', description: 'A declaration file from the list this tool returned.' },
      },
      required: ['name'],
      additionalProperties: false,
    },
    describe: (input) => `read about ${String(input.name ?? '')}`,
    untrustedSource: 'the npm registry, where anyone can publish',
    maxResultChars: 16_000,
    run: async (input, ctx) => {
      const text = (key: string) => (typeof input[key] === 'string' && input[key] ? (input[key] as string) : undefined);
      const p = await packageInfo(ctx.siteId, text('name') ?? '', text('version'));
      const declarations = await declarationLines(p, text('file'));
      if (text('file')) return { content: declarations.slice(0, 2).join('\n') };
      return {
        content: [
          `${p.name}@${p.version} — ${p.description ?? ''}`,
          ...(p.deprecated ? [`DEPRECATED: ${p.deprecated}`] : []),
          `Licence ${p.license ?? 'not given'}; ${p.weekly ?? '?'} downloads/week; ${p.unpackedBytes ? `${Math.round(p.unpackedBytes / 1024)} kB unpacked` : 'size unknown'}`,
          `Peers: ${Object.entries(p.peers).map(([n, v]) => `${n} ${v}`).join(', ') || 'none'}`,
          ...advisoryLines(p.advisories),
          ...declarations,
        ].join('\n'),
      };
    },
  },
  {
    name: 'change_packages',
    description:
      "Add, update or remove the site's npm packages: npm resolves them and writes package.json and package-lock.json together, with the peers and @types they need. ALWAYS use this instead of editing package.json by hand, which leaves the lockfile behind. Put everything one feature needs in one call. The preview, check_types and check_build then use exactly the locked versions.",
    input_schema: {
      type: 'object',
      properties: {
        changes: {
          type: 'array',
          items: {
            type: 'object',
            properties: {
              name: { type: 'string' },
              version: { type: 'string', description: 'A version, range or tag. Omit for the latest that is at least three days old.' },
              dev: { type: 'boolean', description: 'Only the build needs it.' },
              remove: { type: 'boolean' },
            },
            required: ['name'],
            additionalProperties: false,
          },
        },
      },
      required: ['changes'],
      additionalProperties: false,
    },
    risk: 'dangerous',
    describe: (input) => `change packages: ${list(input)}`,
    summarize: (input) => `Change the site's npm packages: ${list(input)}`,
    run: async (input, ctx) => {
      const changes = changesOf(input);
      if (changes.length === 0) return { content: 'Name at least one package in `changes`.', isError: true };
      const before = dependenciesOf(ctx.files(), ['dependencies', 'devDependencies']);
      const { files, advisories } = await changeSitePackages(ctx.siteId, ctx.files(), changes);
      const paths: string[] = [];
      for (const [path, text] of Object.entries(files)) {
        // Read again here: somebody may have typed in package.json while npm was choosing.
        const current = ctx.files()[path];
        if (current === text) continue;
        const wrote =
          current === undefined ? ctx.tx.create(path, text) : ctx.tx.replaceRange(path, { startLine: 1, endLine: current.split('\n').length, text });
        if (wrote.isError) return wrote;
        paths.push(path);
      }
      const after = dependenciesOf(files, ['dependencies', 'devDependencies']);
      const lines = [...new Set([...Object.keys(before), ...Object.keys(after)])]
        .filter((n) => before[n] !== after[n])
        .map((n) => (after[n] ? `${n} ${after[n]}${before[n] ? ` (was ${before[n]})` : ''}` : `${n} removed`));
      return { content: [lines.join('\n') || 'Nothing changed.', ...advisoryLines(advisories)].join('\n'), paths };
    },
  },
];

/** For the `dependencies` tool: who decides the versions, and what that means for changing them. */
export function lockNote(files: Readonly<Record<string, string>>): string {
  const other = foreignLock(files);
  if (other) return `Locked by ${other}, which change_packages cannot write: use what is installed, or ask the user to change packages where that file is maintained.`;
  return 'package-lock.json' in files
    ? 'Locked by package-lock.json: the preview and the published site use exactly those versions.'
    : 'Not locked yet: the first change_packages call writes package-lock.json.';
}
