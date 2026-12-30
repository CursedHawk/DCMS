import { api } from '../../../lib/api';
import type { ToolOutcome, ToolSpec } from '../../agent/contracts';
import { changeFunctionsPackage, changeSitePackages, declaredPackages, foreignLock, PACKAGE_FILES, packagesApi, type Ecosystem, type FoundPackage, type PackageAdvisory, type PackageChange } from '../functions/packages';
import { inReader, type InstalledPackage } from '../packages';
import { dependenciesOf } from '../preview/packages';
import type { CheckToolContext } from './checkTools';

/**
 * Packages for the site agents (ADR 0051) and the Functions agent (ADR 0031). Finding and reading about one is free; changing the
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

export function packageInfo(packages: string, name: string, version?: string): Promise<PackageInfo> {
  const query = new URLSearchParams({ name, types: 'false', ...(version ? { version } : {}) });
  return api.get<PackageInfo>(`${packages}/info?${query}`);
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

/** Puts a change's files in the run's draft; the paths written, or the edit that was refused. */
function write(ctx: CheckToolContext, files: Record<string, string>): string[] | ToolOutcome {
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
  return paths;
}

function changedLines(before: Record<string, string>, after: Record<string, string>): string {
  return (
    [...new Set([...Object.keys(before), ...Object.keys(after)])]
      .filter((n) => before[n] !== after[n])
      .map((n) => (after[n] ? `${n} ${after[n]}${before[n] ? ` (was ${before[n]})` : ''}` : `${n} removed`))
      .join('\n') || 'Nothing changed.'
  );
}

const foundLines = (found: FoundPackage[]) =>
  found
    .map((p) =>
      [
        `${p.name} ${p.version}`,
        // NuGet's search says neither.
        ...(p.weekly === undefined ? [] : [` — ${p.weekly ?? '?'} downloads/week, published ${p.published?.slice(0, 10) ?? '?'}, ${p.license ?? 'no licence given'}`]),
        `\n  ${p.description ?? ''}`,
      ].join(''),
    )
    .join('\n') || 'Nothing found.';

const infoTool = (functionsApi?: string): ToolSpec<CheckToolContext> => ({
  name: 'package_info',
  description:
    'One npm package: version, licence, peer dependencies, deprecation, security advisories and its TypeScript declarations. Read the declarations before using a package whose API you are not certain of: they are the version you will get, your memory may not be. Pass `version` for the one already installed, and `file` for another of the listed declaration files.',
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
    const p = await packageInfo(packagesApi(ctx.siteId, functionsApi), text('name') ?? '', text('version'));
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
});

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
      return { content: foundLines(found) };
    },
  },
  infoTool(),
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
      const paths = write(ctx, files);
      if (!Array.isArray(paths)) return paths;
      const after = dependenciesOf(files, ['dependencies', 'devDependencies']);
      return { content: [changedLines(before, after), ...advisoryLines(advisories)].join('\n'), paths };
    },
  },
];

const ecosystemOf = (input: Record<string, unknown>): Ecosystem => (input.ecosystem === 'nuget' ? 'nuget' : 'npm');
const ECOSYSTEM = { type: 'string', enum: ['npm', 'nuget'], description: 'npm for TypeScript functions (the default), nuget for C#.' };

/** The same three for a Functions app, whose packages are npm's and NuGet's. `functionsApi` is its admin path. */
export function functionsPackageTools(functionsApi: string): ToolSpec<CheckToolContext>[] {
  const [search, , change] = PACKAGE_TOOLS;
  return [
    {
      ...search,
      description:
        'Search npm or NuGet for a package a function could use: name, latest version and description, for npm also weekly downloads and publish date. Use it to check a package name instead of recalling it. A function has no Node.js, files or sockets: prefer packages that need none.',
      input_schema: {
        type: 'object',
        properties: { query: { type: 'string', description: 'Words or a package name.' }, ecosystem: ECOSYSTEM },
        required: ['query'],
        additionalProperties: false,
      },
      describe: (input) => `search ${ecosystemOf(input) === 'nuget' ? 'NuGet' : 'npm'} for ${String(input.query ?? '')}`,
      untrustedSource: 'a public package registry, where anyone can publish',
      run: async (input) => ({
        content: foundLines(
          await api.get<FoundPackage[]>(
            `${functionsApi}/packages/search?ecosystem=${ecosystemOf(input)}&q=${encodeURIComponent(String(input.query ?? ''))}`,
          ),
        ),
      }),
    },
    infoTool(functionsApi),
    {
      ...change,
      summarize: (input) => `Change the ${ecosystemOf(input) === 'nuget' ? 'NuGet' : 'npm'} packages: ${list(input)}`,
      description:
        "Add, update or remove the functions' packages: writes package.json and package-lock.json (npm), or Functions.csproj and packages.lock.json (NuGet), together. ALWAYS use this instead of editing those files by hand: a lock that does not match fails the build. Peer dependencies are not added: name them too. Run functions_check afterwards; it says when a package cannot run here.",
      input_schema: {
        type: 'object',
        properties: {
          ecosystem: ECOSYSTEM,
          changes: {
            type: 'array',
            items: {
              type: 'object',
              properties: {
                name: { type: 'string' },
                version: { type: 'string', description: 'A version or range (npm), an exact version (NuGet). Omit for the latest.' },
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
      run: async (input, ctx) => {
        const changes = changesOf(input);
        if (changes.length === 0) return { content: 'Name at least one package in `changes`.', isError: true };
        const ecosystem = ecosystemOf(input);
        const versions = (files: Readonly<Record<string, string>>) =>
          Object.fromEntries(declaredPackages(files).filter((p) => p.ecosystem === ecosystem).map((p) => [p.name, p.version]));
        const before = versions(ctx.files());
        // The server changes one at a time; the draft is written once all of them resolved.
        let files = Object.fromEntries(PACKAGE_FILES[ecosystem].filter((f) => f in ctx.files()).map((f) => [f, ctx.files()[f]]));
        let advisories: PackageAdvisory[] | null | undefined;
        for (const c of changes) {
          const answer = await changeFunctionsPackage(functionsApi, files, { ecosystem, name: c.name, version: c.version, remove: c.remove ?? false });
          files = { ...files, ...answer.files };
          advisories = answer.advisories;
        }
        const paths = write(ctx, files);
        if (!Array.isArray(paths)) return paths;
        return { content: [changedLines(before, versions(files)), ...(ecosystem === 'npm' ? advisoryLines(advisories) : [])].join('\n'), paths };
      },
    },
  ];
}

/** For the `dependencies` tool: who decides the versions, and what that means for changing them. */
export function lockNote(files: Readonly<Record<string, string>>): string {
  const other = foreignLock(files);
  if (other) return `Locked by ${other}, which change_packages cannot write: use what is installed, or ask the user to change packages where that file is maintained.`;
  return 'package-lock.json' in files
    ? 'Locked by package-lock.json: the preview and the published site use exactly those versions.'
    : 'Not locked yet: the first change_packages call writes package-lock.json.';
}
