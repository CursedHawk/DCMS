import { readdirSync, readFileSync, realpathSync, statSync } from 'node:fs';
import { join } from 'node:path';
import ts from 'typescript';
import { beforeAll, describe, expect, it } from 'vitest';
import { createAngularProject, type AngularProject } from './angularService';

const libs = new Map<string, string>();
const files = new Map<string, { version: number; text: () => string }>();
const put = (path: string, text: string) => files.set(path, { version: (files.get(path)?.version ?? 0) + 1, text: () => text });

/** The declarations the editor reads from the packages' archives. */
function addPackage(name: string, root = join(process.cwd(), 'node_modules', name)) {
  const walk = (dir: string) => {
    for (const entry of readdirSync(join(root, dir))) {
      const path = join(dir, entry);
      if (statSync(join(root, path)).isDirectory()) walk(path);
      else if (/\.d\.[cm]?ts$|^package\.json$/.test(path)) libs.set(`/node_modules/${name}/${path}`, readFileSync(join(root, path), 'utf8'));
    }
  };
  walk('');
}

const TEMPLATE = '<h1>{{ title }}</h1>\n<app-card [label]="title" (picked)="pick($event)" />\n';
let project: AngularProject;
const service = () => project.update(files, libs);
const messages = (file: string) => service().getSemanticDiagnostics(file).map((d) => ts.flattenDiagnosticMessageText(d.messageText, '\n'));

beforeAll(() => {
  ['@angular/core', '@angular/common', 'rxjs'].forEach((name) => addPackage(name));
  put('/tsconfig.json', '{ "files": [], "compilerOptions": { "strict": true, "target": "ES2022", "module": "preserve", "moduleResolution": "bundler", "experimentalDecorators": true, "lib": ["ES2022", "DOM"], "types": [] }, "angularCompilerOptions": { "strictTemplates": true } }');
  put('/src/card.ts', "import { Component, input, output } from '@angular/core';\n@Component({ selector: 'app-card', template: '<b (click)=\"picked.emit(1)\">{{ label() }}</b>' })\nexport class Card { readonly label = input.required<string>(); readonly picked = output<number>(); }\n");
  put('/src/app.ts', "import { Component } from '@angular/core';\nimport { Card } from './card';\n@Component({ selector: 'app-root', imports: [Card], templateUrl: './app.html' })\nexport class App { protected title = 'Hi'; protected pick(n: number) { return n; } }\n");
  put('/src/app.html', TEMPLATE);
  project = createAngularProject();
}, 60_000);

describe('the Angular language service', () => {
  it('checks a template file, and again once either file changes', () => {
    expect(messages('/src/app.html')).toEqual([]);
    expect(messages('/src/app.ts')).toEqual([]);
    put('/src/app.html', TEMPLATE.replace('{{ title }}', '{{ titel }}'));
    expect(messages('/src/app.html').join()).toContain("Property 'titel' does not exist on type 'App'");
    put('/src/app.ts', files.get('/src/app.ts')!.text().replace("title = 'Hi'", "titel = 'Hi'; protected title = 1"));
    expect(messages('/src/app.html').join()).toContain("Type 'number' is not assignable to type 'string'");
    put('/src/app.ts', files.get('/src/app.ts')!.text().replace("titel = 'Hi'; protected title = 1", "title = 'Hi'"));
    put('/src/app.html', TEMPLATE);
    expect(messages('/src/app.html')).toEqual([]);
  }, 60_000);

  it('says which input a component needs, as ng build does', () => {
    put('/src/app.html', '<app-card />');
    expect(messages('/src/app.html').join()).toContain("Required input 'label' from component Card must be specified");
    put('/src/app.html', TEMPLATE);
  });

  it('completes, explains, finds and renames across a template and its class', () => {
    const at = TEMPLATE.indexOf('title') + 2;
    const names = service().getCompletionsAtPosition('/src/app.html', at, {})?.entries.map((e) => e.name);
    expect(names).toEqual(expect.arrayContaining(['title', 'pick']));
    expect(ts.displayPartsToString(service().getQuickInfoAtPosition('/src/app.html', at)?.displayParts)).toContain('App.title: string');
    expect(service().getDefinitionAndBoundSpan('/src/app.html', at)?.definitions?.[0].fileName).toBe('/src/app.ts');
    const renamed = service().findRenameLocations('/src/app.html', at, false, false, {}) ?? [];
    expect(renamed.map((r) => r.fileName).sort()).toEqual(['/src/app.html', '/src/app.html', '/src/app.ts']);
  });

  it('sees a file added later, and one removed', () => {
    put('/src/extra.ts', 'export const extra: string = 1;\n');
    put('/src/app.ts', `${files.get('/src/app.ts')!.text()}export { extra } from './extra';\n`);
    expect(messages('/src/app.ts')).toEqual([]);
    expect(messages('/src/extra.ts').join()).toContain("Type 'number' is not assignable");
    files.delete('/src/extra.ts');
    expect(messages('/src/app.ts').join()).toContain("Cannot find module './extra'");
  });
});

/** The starter as SiteTemplates.cs assembles it, against the sample tenant's API client. */
it('finds nothing wrong with the starter site', () => {
  ['@angular/router', '@angular/platform-browser'].forEach((name) => addPackage(name));
  // Angular's own dependency, beside it.
  addPackage('tslib', join(realpathSync(join(process.cwd(), 'node_modules/@angular/core')), '../../tslib'));
  const packages = join(process.cwd(), '../../packages');
  const site = new Map<string, { version: number; text: () => string }>();
  const add = (from: string, to: string) => {
    const path = join(packages, from);
    if (statSync(path).isDirectory()) readdirSync(path).forEach((name) => add(join(from, name), join(to, name)));
    else site.set(to, { version: 1, text: () => readFileSync(path, 'utf8') });
  };
  const react = 'site-template-react';
  add('site-template-angular/template', '/');
  add(`${react}/shared/src/api`, '/src/api');
  add(`${react}/shared/src/styles`, '/src/styles');
  for (const file of ['src/dcms/analytics.ts', 'src/dcms/access-core.ts', 'src/lib/api.ts']) add(`${react}/shared/${file}`, `/${file}`);
  for (const file of ['src/lib/content.ts', 'src/site.ts', 'src/styles.css']) add(`${react}/templates/content/${file}`, `/${file}`);

  const starter = createAngularProject().update(site, new Map(libs));
  const wrong = [...site.keys()]
    .filter((file) => /^\/src\/.*\.(ts|html)$/.test(file))
    .flatMap((file) => starter.getSemanticDiagnostics(file).map((d) => `${file}: ${ts.flattenDiagnosticMessageText(d.messageText, '\n')}`));
  expect(wrong).toEqual([]);
}, 60_000);
