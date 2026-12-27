import { emptySiteManifest } from '@dcms/gjs-schema';
import { describe, expect, it } from 'vitest';
import { moveLink, moveMenuItem, siteMenus } from './menus';
import { readProject } from './project';
import { starterFiles } from './starter';

const nav = (inner: string) => `<header class="x"><a href="/">Logo</a><nav data-dcms-nav="menu">${inner}</nav></header>`;

describe('site menus', () => {
  it('moves a link and leaves the rest of the document alone', () => {
    const html = nav('\n  <a href="/">Home</a>\n  <span>|</span>\n  <a href="/a" class="b">A &amp; B</a>\n  <a href="/c">C</a>\n');
    expect(moveLink(html, 0, 2, 0)).toBe(
      nav('\n  <a href="/c">C</a>\n  <span>|</span>\n  <a href="/">Home</a>\n  <a href="/a" class="b">A &amp; B</a>\n'),
    );
    expect(moveLink(html, 1, 0, 1)).toBe(html);
  });

  it('moves a list entry with the submenu it holds', () => {
    const shop = '<li><a href="/shop">Shop</a><ul><li><a href="/shop/new">New</a></li></ul></li>';
    const home = '<li><a href="/">Home</a></li>';
    expect(moveLink(nav(`<ul>${home}${shop}</ul>`), 0, 1, 0)).toBe(nav(`<ul>${shop}${home}</ul>`));
  });

  it('finds the menus visitors see, and moves only the one asked for', () => {
    const files = starterFiles('Acme');
    const links = '<a href="/">Home</a><a href="/about">About</a>';
    files['regions/header.html'] = nav(links);
    files['regions/footer.html'] = `<footer><nav data-dcms-nav="menu">${links}</nav><nav data-dcms-nav="menu"><a href="/x">X</a><a href="/y"><svg></svg></a></nav></footer>`;
    const project = readProject(files).project!;

    const menus = siteMenus(project);
    // Not site.json's own: a new site does not render it.
    expect(menus.map((m) => [m.label, m.items.map((i) => i.label)])).toEqual([
      ['Header', ['Home', 'About']],
      ['Footer', ['Home', 'About']],
      ['Footer 2', ['X', '/y']],
    ]);
    const after = siteMenus(moveMenuItem(project, menus[1]!, 0, 1));
    expect(after.map((m) => m.items[0]!.label)).toEqual(['Home', 'About', 'X']);
  });

  it('orders site.json’s menu on a site that renders it', () => {
    const manifest = { ...emptySiteManifest('Acme'), nav: [{ label: 'Home', path: '/' }, { label: 'About', path: '/about' }] };
    const project = readProject({ 'site.json': JSON.stringify(manifest) }).project!;
    const [menu] = siteMenus(project);
    expect(menu!.kind).toBe('manifest');
    expect(moveMenuItem(project, menu!, 1, 0).manifest.nav.map((n) => n.label)).toEqual(['About', 'Home']);
  });
});
