import { expect, it } from 'vitest';
import { filesToCheck, toTypeProblems } from '../ide/diagnostics/typeCheck';
import { angularBuild, frameworkOf, hasAngularService } from './framework';

const manifest = (version: string) => ({ 'package.json': JSON.stringify({ dependencies: { '@angular/core': version } }) });

it('takes the framework from package.json, and React for anything else', () => {
  expect(frameworkOf(manifest('21.2.28'))).toBe('angular');
  expect(frameworkOf({ 'package.json': '{ "dependencies": { "react": "19.2.7" } }' })).toBe('react');
  expect(frameworkOf({ 'package.json': '{ half' })).toBe('react');
  expect(frameworkOf({})).toBe('react');
});

it("offers Angular's language service to the version it is for", () => {
  expect(['21.2.28', '^21.0.0', '~21.1.0'].map((v) => hasAngularService(manifest(v)))).toEqual([true, true, true]);
  expect(['20.3.0', '^22.0.0', '210.0.0', 'latest'].map((v) => hasAngularService(manifest(v)))).toEqual([false, false, false, false]);
});

it('starts from what angular.json names, or from what the Angular CLI would', () => {
  const build = { browser: 'src/start.ts', index: { input: 'src/page.html' }, polyfills: ['zone.js'], styles: ['src/a.css', { input: 'node_modules/x/x.css' }, { input: 'lazy.css', inject: false }] };
  const projects = { lib: { projectType: 'library' }, app: { projectType: 'application', architect: { build: { options: build } } } };
  expect(angularBuild({ 'angular.json': JSON.stringify({ projects }) })).toEqual({
    entry: 'src/start.ts',
    index: 'src/page.html',
    polyfills: ['zone.js'],
    styles: ['src/a.css', 'node_modules/x/x.css'],
  });
  expect(angularBuild({ 'angular.json': '{ half' })).toEqual({ entry: 'src/main.ts', index: 'src/index.html', polyfills: [], styles: [] });
});

it('checks every template once a class changed, and none in another kind of site', () => {
  const files = { ...manifest('21.2.28'), 'src/a.ts': '', 'src/a.html': '', 'src/b.html': '', 'src/a.css': '' };
  expect(filesToCheck(['src/a.ts', 'src/a.css'], files)).toEqual(['src/a.ts', 'src/a.html', 'src/b.html']);
  expect(filesToCheck(['src/b.html'], files)).toEqual(['src/b.html']);
  expect(filesToCheck(['src/a.ts', 'src/b.html'], { ...files, 'package.json': '{}' })).toEqual(['src/a.ts']);
});

it("names Angular's errors as its documentation does", () => {
  expect(toTypeProblems('a.html', 'x', [{ category: 1, code: -998002, start: 0, length: 1, messageText: 'No such input.' }])[0].text).toBe('NG8002: No such input.');
});
