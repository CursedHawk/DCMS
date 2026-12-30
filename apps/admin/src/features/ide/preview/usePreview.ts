import { useCallback, useEffect, useRef, useState } from 'react';
import { versions as paletteVersions } from 'virtual:dcms-palette-types';
import { useVfs } from '../../site-source';
import { angularBuild, isAngular } from '../../site-source/framework';
import { previewEntry } from '../paths';
import { siteVersions } from './packages';
import { startActivity, type Tracked } from '../../site-source/activity';
import type { BuildProgress, BuildRequest, BuildResponse } from './bundler.worker';
import { toProblems, type BuildProblem } from './problems';
import { publishBuildResult } from './buildBroker';
import { BRIDGE_SCRIPT, clearPreviewMessages } from './previewBridge';
import BundlerWorker from './bundler.worker?worker';

// Drives the esbuild-wasm worker: it rebuilds the preview once the user has
// stopped editing for a few seconds (continuous "build on idle"), and also on
// demand via the returned `refresh()`. Hands back an <iframe> srcdoc plus any
// build error.

export interface PreviewState {
  srcdoc: string | null;
  error: string | null;
  building: boolean;
  /**
   * Every message the last build reported, with its location — what the Problems view lists.
   * Errors and warnings both: a build that succeeds can still have something to say, and those
   * warnings used to be discarded in the worker.
   */
  problems: BuildProblem[];
}

// How long the file map must sit unchanged before we auto-rebuild. Kept
// generous so a burst of keystrokes results in a single build once the user
// pauses, rather than one build per change.
const DEBOUNCE_MS = 3000;

// Tailwind v4's in-browser compiler: reads the <style type="text/tailwindcss">
// block, scans the rendered DOM for class names, and injects the utilities —
// the client-side stand-in for the offline build's Tailwind Vite plugin. This
// must be the standalone IIFE bundle (unpkg serves it as a classic script);
// esm.sh would rewrite it to an ES module that a classic <script> can't run.
const TAILWIND_BROWSER_CDN = 'https://unpkg.com/@tailwindcss/browser@4';

/** What the page holds before the app starts: an Angular site's own index.html, which names its root element. */
export function pageOf(files: Readonly<Record<string, string>>): { head: string; body: string } {
  const html = isAngular(files) ? files[angularBuild(files).index] : undefined;
  if (html === undefined) return { head: '', body: '<div id="root"></div>' };
  const page = new DOMParser().parseFromString(html, 'text/html');
  // Web fonts and icons. Not <base>, which would point the page's addresses at the console.
  const head = [...page.head.querySelectorAll('link[rel="stylesheet"][href^="https:"], style')].map((e) => e.outerHTML).join('\n');
  return { head, body: page.body.innerHTML };
}

function shell(js: string, css: string, usesTailwind: boolean, page: { head: string; body: string }): string {
  const styles = usesTailwind
    ? `<style type="text/tailwindcss">${css}</style>
    <script src="${TAILWIND_BROWSER_CDN}"></script>`
    : `<style>${css}</style>`;
  return `<!doctype html>
<html>
  <head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <style>html,body{margin:0}</style>
    ${page.head}
    ${styles}
  </head>
  <body>
    <!-- Console/error/network capture for the agent's preview tools. A classic script, and
         first, so it is installed before the app runs and catches a throw during module
         evaluation. -->
    <script>${BRIDGE_SCRIPT}</script>
    ${page.body}
    <script type="module">${js}</script>
  </body>
</html>`;
}

export interface PreviewControls extends PreviewState {
  refresh: () => void;
}

export function usePreview(enabled: boolean, siteId: string, refreshKey = 0): PreviewControls {
  const rev = useVfs((s) => s.rev);
  const loaded = useVfs((s) => s.loaded);
  const [state, setState] = useState<PreviewState>({
    srcdoc: null,
    error: null,
    building: false,
    problems: [],
  });
  const workerRef = useRef<Worker | null>(null);
  const reqId = useRef(0);
  const activity = useRef<Tracked | undefined>(undefined);
  const didInitialBuild = useRef(false);
  // The VFS revision the in-flight build was started from, so a published result can say which
  // version of the project it describes.
  const builtRev = useRef(0);

  // Lazily create the worker the first time a preview is requested.
  useEffect(() => {
    if (!enabled) return;
    if (!workerRef.current) workerRef.current = new BundlerWorker();
    const worker = workerRef.current;
    const onMessage = (e: MessageEvent<BuildResponse | BuildProgress>) => {
      const data = e.data;
      if (data.id === undefined) {
        activity.current?.update({ done: data.fetched });
        return;
      }
      if (data.id !== reqId.current) return; // ignore stale builds
      activity.current?.done();
      // A path is a project file exactly when the VFS has it. That is also what keeps a
      // problem in a CDN dependency from offering to open a tab on a file that does not exist.
      const files = useVfs.getState().files;
      const problems = toProblems(data.messages, data.warnings, (path) => files[path] != null);

      // Publish before setState so the agent's `check_build` sees the result on the same tick
      // the pane does, rather than a render later.
      publishBuildResult(data.ok, problems, builtRev.current);

      if (data.ok) {
        setState({
          srcdoc: shell(data.js ?? '', data.css ?? '', data.usesTailwind ?? false, pageOf(files)),
          error: null,
          building: false,
          problems,
        });
      } else {
        setState((s) => ({
          ...s,
          error: data.error ?? 'Build failed',
          building: false,
          problems,
        }));
      }
    };
    worker.addEventListener('message', onMessage);
    return () => {
      worker.removeEventListener('message', onMessage);
      activity.current?.done();
    };
  }, [enabled]);

  // Dispose the worker on unmount.
  useEffect(() => {
    return () => {
      workerRef.current?.terminate();
      workerRef.current = null;
    };
  }, []);

  // Kick off a build right now (used by the initial render and by refresh()).
  const build = useCallback(() => {
    const files = useVfs.getState().snapshot();
    const entry = previewEntry(files);
    if (!entry) {
      setState({
        srcdoc: null,
        error: 'No preview entry (expected src/main.tsx, or what angular.json calls "browser").',
        building: false,
        problems: [{ severity: 'error', text: 'No preview entry (expected src/main.tsx, or what angular.json calls "browser").' }],
      });
      return;
    }
    const id = ++reqId.current;
    builtRev.current = useVfs.getState().rev;
    // Errors from the previous version of the code are worse than no errors: the agent would
    // try to fix something it has already fixed.
    clearPreviewMessages();
    activity.current?.done();
    activity.current = startActivity('preview');
    setState((s) => ({ ...s, building: true }));
    const req: BuildRequest = {
      id,
      files,
      entry,
      versions: previewVersions(files),
      previewBaseUrl: `/api/admin/sites/${siteId}/preview`,
    };
    workerRef.current?.postMessage(req);
  }, [siteId]);

  // Auto-rebuild: show the first preview as soon as the project loads, then
  // rebuild only once edits have settled for DEBOUNCE_MS.
  useEffect(() => {
    if (!enabled || !loaded) return;
    if (!didInitialBuild.current) {
      didInitialBuild.current = true;
      build();
      return;
    }
    const handle = setTimeout(build, DEBOUNCE_MS);
    return () => clearTimeout(handle);
  }, [enabled, loaded, rev, build]);

  // Force an immediate rebuild when the caller bumps refreshKey (e.g. after a
  // sandbox reset). Skips the initial 0 so it doesn't double-build on mount.
  useEffect(() => {
    if (!enabled || !loaded || refreshKey === 0) return;
    build();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [refreshKey]);

  return { ...state, refresh: build };
}

/** The versions a preview uses where the site has no lockfile: its package.json's, then the palette's. */
export function previewVersions(files: Readonly<Record<string, string>>): Record<string, string> {
  return siteVersions(files, paletteVersions);
}
