import { arrayMove } from '@dcms/ui';
import { NAV_ATTR } from '@dcms/gjs-blocks';
import type { Project } from './project';

/**
 * The menus of a Mode A site, as its visitors see them: links written into a header, a footer or a
 * page. `site.json.nav` is one too, but only on a site that still renders it (`renderNav`).
 */
export interface SiteMenu {
  kind: 'region' | 'page' | 'manifest';
  /** The region's or page's slug. */
  slug: string;
  /** Which menu of that document. */
  at: number;
  label: string;
  items: { label: string; to: string }[];
}

/** A template's content is inert: nothing in it loads or runs, and a stray `<tr>` survives. */
function parse(html: string): HTMLTemplateElement {
  const template = document.createElement('template');
  template.innerHTML = html;
  return template;
}

const menusIn = (template: HTMLTemplateElement) => [...template.content.querySelectorAll(`[${NAV_ATTR}="menu"]`)];

const linkOf = (el: Element) => (el.matches('a[href]') ? el : el.querySelector('a[href]'));

/** What moves: each child that is or holds a link, a submenu with its parent; in the menu or its one list. */
function entries(menu: Element): Element[] {
  const only = menu.children.length === 1 ? menu.children[0]! : null;
  return [...(only?.matches('ul, ol') ? only : menu).children].filter((el) => linkOf(el) !== null);
}

/** Every menu with an order to choose: two links or more. */
export function siteMenus(project: Project): SiteMenu[] {
  const inDocument = (kind: 'region' | 'page', slug: string, label: string, html: string): SiteMenu[] =>
    // Most pages have none, and this runs on every change.
    !html.includes(NAV_ATTR)
      ? []
      : menusIn(parse(html)).map((menu, at) => ({
          kind,
          slug,
          at,
          label: at === 0 ? label : `${label} ${at + 1}`,
          items: entries(menu).map((el) => {
            const link = linkOf(el)!;
            const to = link.getAttribute('href')!;
            return { label: link.textContent?.trim() || link.getAttribute('aria-label') || to, to };
          }),
        }));
  const { manifest } = project;
  return [
    ...(manifest.settings.renderNav
      ? [{ kind: 'manifest' as const, slug: '', at: 0, label: '', items: manifest.nav.map((n) => ({ label: n.label, to: n.path })) }]
      : []),
    ...project.regions.flatMap((r) => inDocument('region', r.entry.slug, r.entry.label, r.html)),
    ...project.pages.flatMap((p) => inDocument('page', p.entry.slug, p.entry.title, p.html)),
  ].filter((menu) => menu.items.length > 1);
}

/** The document with one link of its `at`-th menu moved; whatever else the menu holds keeps its place. */
export function moveLink(html: string, at: number, from: number, to: number): string {
  const template = parse(html);
  const menu = menusIn(template)[at];
  if (!menu) return html;
  const before = entries(menu);
  const places = before.map((el) => {
    const place = document.createComment('');
    el.replaceWith(place);
    return place;
  });
  arrayMove(before, from, to).forEach((el, i) => places[i]!.replaceWith(el));
  return template.innerHTML;
}

export function moveMenuItem(project: Project, menu: SiteMenu, from: number, to: number): Project {
  if (menu.kind === 'manifest') {
    return { ...project, manifest: { ...project.manifest, nav: arrayMove(project.manifest.nav, from, to) } };
  }
  const moved = <T extends { entry: { slug: string }; html: string }>(docs: T[]) =>
    docs.map((d) => (d.entry.slug === menu.slug ? { ...d, html: moveLink(d.html, menu.at, from, to) } : d));
  return menu.kind === 'region' ? { ...project, regions: moved(project.regions) } : { ...project, pages: moved(project.pages) };
}
