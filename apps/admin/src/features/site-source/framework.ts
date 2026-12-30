import { dependenciesOf } from '../ide/preview/packages';

type Files = Readonly<Record<string, string>>;

/** Whether a site is an Angular project: its package.json says so, so it can never disagree with the repository. */
export const isAngular = (files: Files): boolean => '@angular/core' in dependenciesOf(files);

/** What the site's DCMS-owned files (`src/api/`, `src/dcms/`) are generated for. */
export type SiteFramework = 'react' | 'angular';
export const frameworkOf = (files: Files): SiteFramework => (isAngular(files) ? 'angular' : 'react');

/** The major version of Angular the editor's language service is for (package.json's @angular/language-service). */
export const ANGULAR_SERVICE_MAJOR = 21;

/** Whether that service can answer for this site. Another major's templates would be judged by the wrong rules. */
export const hasAngularService = (files: Files): boolean =>
  /^[\^~]?(\d+)/.exec(dependenciesOf(files)['@angular/core'] ?? '')?.[1] === String(ANGULAR_SERVICE_MAJOR);

/** A diagnostic's code as it is written. Angular's own are below zero, and its documentation calls them NG8002. */
export const codeOf = (code: number): string => (code < 0 ? `NG${String(-code).slice(2)}` : `${code}`);

export interface AngularBuild {
  entry: string;
  index: string;
  /** Project files and package specifiers, in the order the page loads them. */
  styles: string[];
  polyfills: string[];
}

/** What the project's own `ng build` starts from, or the Angular CLI's defaults where angular.json does not say. */
export function angularBuild(files: Files): AngularBuild {
  let options: Record<string, unknown> = {};
  try {
    const { projects = {} } = JSON.parse(files['angular.json'] ?? '{}') as {
      projects?: Record<string, { projectType?: string; architect?: Targets; targets?: Targets }>;
    };
    const project = Object.values(projects).find((p) => p.projectType !== 'library');
    options = (project?.architect ?? project?.targets)?.build?.options ?? {};
  } catch {
    // An unreadable angular.json is the build's to report.
  }
  const text = (value: unknown) => (typeof value === 'string' ? value : undefined);
  const list = (value: unknown) =>
    (Array.isArray(value) ? value : [value]).flatMap((v) => {
      const entry = v as { input?: unknown; inject?: unknown } | undefined;
      // A stylesheet with "inject": false is loaded by the site itself, if at all.
      return entry?.inject === false ? [] : (text(v) ?? text(entry?.input) ?? []);
    });
  return {
    entry: text(options.browser) ?? text(options.main) ?? 'src/main.ts',
    index: text(options.index) ?? text((options.index as { input?: unknown } | undefined)?.input) ?? 'src/index.html',
    styles: list(options.styles),
    polyfills: list(options.polyfills),
  };
}

type Targets = { build?: { options?: Record<string, unknown> } };
