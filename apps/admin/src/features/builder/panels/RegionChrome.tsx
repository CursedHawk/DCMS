import { applyNav } from '@dcms/gjs-blocks';
import { regionsForPage, type RegionEntry } from '@dcms/gjs-schema';
import type { Editor } from 'grapesjs';
import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { inertMarkup } from '../inertMarkup';
import { useBuilder } from '../store';
import { CHROME_ATTR, CHROME_EVENT } from './chrome';

/**
 * Draws the page's shared chrome — header, navigation, footer — around the page
 * being edited.
 *
 * Regions are not part of the page file, so without this the canvas shows a page
 * floating in nothing while the published site has a header above it and a
 * footer below. Authors were laying out hero sections against a top edge that
 * does not exist.
 *
 * The chrome is painted as **plain DOM outside the GrapesJS wrapper**, never as
 * components: everything inside the wrapper is serialized into `pages/*.html` on
 * the next capture, so a region drawn as components would be copied into every
 * page that shows it and then drift from the region file. Living outside the
 * wrapper also means GrapesJS will not let the author drag it, which is right —
 * a region is edited as a region, and clicking one switches the canvas to it.
 */

const STYLE_ID = 'dcms-chrome-styles';

export function RegionChrome({ editor }: { editor: Editor | null }) {
  const { t } = useTranslation();
  const project = useBuilder((s) => s.project);
  const activeSlug = useBuilder((s) => s.activeSlug);
  const activeKind = useBuilder((s) => s.activeKind);
  const reloadToken = useBuilder((s) => s.reloadToken);

  useEffect(() => {
    if (!editor) return;
    let disposed = false;
    let timer: ReturnType<typeof setTimeout> | null = null;
    /**
     * What the chrome was last painted from.
     *
     * Repainting is destructive — it throws away the live content PreviewBridge
     * drew inside a region — and `component:mount` fires for every drop and
     * every reload, so an unconditional repaint would blank a region's content
     * repeatedly and bounce the two bridges off each other.
     */
    let painted: string | null = null;

    const run = () => {
      if (disposed) return;
      const doc = editor.Canvas.getDocument();
      const body = doc?.body;
      if (!doc || !body) return;

      const page =
        activeKind === 'page' ? project?.pages.find((p) => p.entry.slug === activeSlug) : undefined;
      const wanted = page && project ? signature(project, page.entry) : '';
      const present = doc.querySelector(`[${CHROME_ATTR}]`) !== null;
      if (wanted === painted && (present || wanted === '')) return;
      painted = wanted;

      injectStyles(doc);
      for (const existing of Array.from(doc.querySelectorAll(`[${CHROME_ATTR}]`))) {
        existing.remove();
      }
      if (!project || !page) return;

      // The wrapper is where the page itself lives; chrome goes on either side
      // of it so the vertical order matches the published document.
      const wrapper = body.querySelector<HTMLElement>('[data-gjs-type="wrapper"]') ?? body.firstElementChild;
      const { before, after } = regionsForPage(project.manifest, page.entry);

      for (const entry of before) {
        const node = chromeNode(doc, entry, project, t);
        if (node) body.insertBefore(node, wrapper);
      }
      for (const entry of after) {
        const node = chromeNode(doc, entry, project, t);
        if (node) body.appendChild(node);
      }

      // Breadcrumbs and the current-page mark are resolved against the page the
      // author is editing, exactly as hydrate.js resolves them against the URL —
      // otherwise a shared header shows the home page's trail on every page of
      // the canvas and the author cannot tell whether it works at all.
      const routes = project.manifest.pages.map((p) => ({ path: p.path, title: p.title }));
      for (const node of Array.from(doc.querySelectorAll<HTMLElement>(`[${CHROME_ATTR}]`))) {
        applyNav(node, page.entry.path, routes);
      }

      // The preview bridge owns whatever is inside these nodes, and everything
      // it painted went away with the nodes we just replaced.
      editor.trigger(CHROME_EVENT);
    };

    const schedule = () => {
      if (timer) clearTimeout(timer);
      timer = setTimeout(run, 120);
    };

    schedule();
    editor.on('canvas:frame:load', schedule);
    // A page load replaces the wrapper, which drops nothing of ours — but the
    // chrome has to end up on the right side of the new one.
    editor.on('component:mount', schedule);

    return () => {
      disposed = true;
      if (timer) clearTimeout(timer);
      editor.off('canvas:frame:load', schedule);
      editor.off('component:mount', schedule);
    };
  }, [editor, project, activeSlug, activeKind, reloadToken, t]);

  return null;
}

type Project = NonNullable<ReturnType<typeof useBuilder.getState>['project']>;

/** Everything a painted chrome depends on, as one comparable string. */
function signature(project: Project, page: Project['pages'][number]['entry']): string {
  const { before, after } = regionsForPage(project.manifest, page);
  const html = (entry: RegionEntry) =>
    project.regions.find((r) => r.entry.slug === entry.slug)?.html ?? '';
  return [
    page.path,
    ...before.map((r) => `before:${r.slug}:${r.label}:${html(r)}`),
    ...after.map((r) => `after:${r.slug}:${r.label}:${html(r)}`),
  ].join('');
}

/** One region, painted, with the affordance that opens it for editing. */
function chromeNode(
  doc: Document,
  entry: RegionEntry,
  project: Project,
  t: (key: string, opts?: Record<string, unknown>) => string,
): HTMLElement | null {
  const region = project.regions.find((r) => r.entry.slug === entry.slug);
  if (!region) return null;

  const host = doc.createElement('div');
  host.setAttribute(CHROME_ATTR, entry.id);
  host.className = `dcms-region dcms-region-${entry.slug}`;

  const content = doc.createElement('div');
  content.className = 'dcms-chrome-content';
  content.innerHTML = inertMarkup(region.html);
  host.appendChild(content);

  const badge = doc.createElement('button');
  badge.type = 'button';
  badge.className = 'dcms-chrome-badge';
  badge.textContent = t('builder.regions.editRegion', { label: entry.label });
  badge.addEventListener('click', (e) => {
    e.preventDefault();
    e.stopPropagation();
    useBuilder.getState().setActiveTarget({ kind: 'region', slug: entry.slug });
  });
  host.appendChild(badge);

  return host;
}

/**
 * The chrome's own styling, inside the canvas iframe.
 *
 * `pointer-events` is off on the content and back on for the badge: a link in a
 * navigation would otherwise navigate the canvas away from the site, and a form
 * in a footer would submit.
 */
function injectStyles(doc: Document): void {
  if (doc.getElementById(STYLE_ID)) return;
  const style = doc.createElement('style');
  style.id = STYLE_ID;
  style.textContent = `
    [${CHROME_ATTR}] { position: relative; }
    [${CHROME_ATTR}] .dcms-chrome-content { pointer-events: none; }
    [${CHROME_ATTR}]::after {
      content: ''; position: absolute; inset: 0; pointer-events: none;
      outline: 1px dashed rgba(148,163,184,.55); outline-offset: -1px;
      background: rgba(148,163,184,.06);
    }
    [${CHROME_ATTR}] .dcms-chrome-badge {
      position: absolute; top: 6px; right: 6px; z-index: 20;
      font: 500 11px/1 ui-sans-serif, system-ui, sans-serif;
      padding: 5px 9px; border-radius: 6px; cursor: pointer;
      border: 1px solid rgba(100,116,139,.35);
      background: rgba(255,255,255,.92); color: #334155;
      opacity: 0; transition: opacity .12s ease;
    }
    [${CHROME_ATTR}]:hover .dcms-chrome-badge { opacity: 1; }
  `;
  doc.head.appendChild(style);
}
