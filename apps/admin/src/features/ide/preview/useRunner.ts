import { useCallback, useEffect, useRef, useState } from 'react';
import { base64ToBytes, isBinaryPath } from '../../site-source/binary';
import { startActivity, type Tracked } from '../../site-source/activity';
import { useVfs } from '../../site-source/vfs';
import { appendOutput } from '../panel/output';
import { publishBuildResult } from './buildBroker';
import { BRIDGE_SCRIPT, clearPreviewMessages } from './previewBridge';
import { plainText, readBuild } from './runnerOutput';
import type { PreviewControls } from './usePreview';

/**
 * A NodeApp site's preview (ADR 0052): its own dev server, run by Node in the browser, in a page at
 * another address (apps/site-runner). This gives that page the draft and every change to it, and
 * reads what the server says.
 */

export type RunnerPhase = 'waiting' | 'booting' | 'packages' | 'starting' | 'ready' | 'failed';

type FromRunner = { dcms: 'runner'; phase?: RunnerPhase | 'server'; output?: string; text?: string; isolated?: boolean };

/** Long enough for a word to be finished; the dev server then rebuilds by itself. */
const DEBOUNCE_MS = 300;
/** The last builds' worth of a server that runs all day. */
const MAX_OUTPUT = 60_000;

/**
 * Tells the site's page what the bundler's router shims tell it elsewhere: where the preview's
 * address bar goes, and where the app went. By the browser's own history, so for any router.
 */
const ADDRESS_SCRIPT = `
(function () {
  var base = '/preview/4200';
  var at = function () { return (location.pathname.indexOf(base) === 0 ? location.pathname.slice(base.length) || '/' : location.pathname) + location.search.replace(/[?&]__vv_kernel=[^&]*/, '') + location.hash; };
  var report = function () { if (window.__dcmsPreviewNav) window.__dcmsPreviewNav(at()); };
  ['pushState', 'replaceState'].forEach(function (name) {
    var original = history[name];
    history[name] = function () { var result = original.apply(this, arguments); report(); return result; };
  });
  addEventListener('popstate', report);
  addEventListener('load', report);
  window.__dcmsPreviewGo = function (to) {
    if (typeof to === 'number') return history.go(to);
    history.pushState(null, '', base + to);
    dispatchEvent(new PopStateEvent('popstate', { state: null }));
  };
})();
`;

const content = (path: string, text: string) => (isBinaryPath(path) ? base64ToBytes(text) : text);

export interface RunnerControls extends PreviewControls {
  frame: { url: string; phase: RunnerPhase; attach: (frame: Window | null) => void };
}

/** `url` is the runner's address; undefined while the site has none, or its preview is closed. */
export function useRunner(url: string | undefined): RunnerControls {
  const rev = useVfs((s) => s.rev);
  const loaded = useVfs((s) => s.loaded);
  const [phase, setPhase] = useState<RunnerPhase>('waiting');
  const [listening, setListening] = useState(false);
  const [state, setState] = useState<Pick<PreviewControls, 'error' | 'problems' | 'building'>>({ error: null, problems: [], building: false });
  const target = useRef<Window | null>(null);
  /** The files as the runner has them. */
  const sent = useRef<Readonly<Record<string, string>> | null>(null);
  const output = useRef('');
  const activity = useRef<Tracked | undefined>(undefined);

  const attach = useCallback((frame: Window | null) => {
    if (target.current === frame) return;
    target.current = frame;
    sent.current = null;
    setListening(false);
    setPhase('waiting');
  }, []);

  const post = useCallback((message: Record<string, unknown>) => target.current?.postMessage(message, url ? new URL(url).origin : '/'), [url]);

  useEffect(() => {
    if (!url) return;
    const { origin } = new URL(url);
    const onMessage = (event: MessageEvent<FromRunner>) => {
      if (event.origin !== origin || event.source !== target.current || event.data?.dcms !== 'runner') return;
      const { phase: at, output: said, text, isolated } = event.data;
      if (said !== undefined) {
        const plain = plainText(said);
        plain.split('\n').forEach((line) => line.trim() && appendOutput('preview', line.trimEnd()));
        if (at !== 'server') return;
        output.current = (output.current + plain).slice(-MAX_OUTPUT);
        const build = readBuild(output.current);
        if (!build) {
          setState((s) => ({ ...s, building: true }));
          return;
        }
        clearPreviewMessages();
        const { files, rev: now } = useVfs.getState();
        const problems = build.problems.map((p) => (p.file && files[p.file] === undefined ? { ...p, file: undefined } : p));
        publishBuildResult(build.ok, problems, now);
        post({ dcms: 'built', ok: build.ok });
        setState({ building: false, problems, error: build.ok ? null : problems.filter((p) => p.severity === 'error').map((p) => p.text).join('\n') || 'Build failed' });
        return;
      }
      if (!at || at === 'server') return;
      if (at === 'waiting') {
        setListening(true);
        if (isolated === false) setState((s) => ({ ...s, error: 'This browser does not isolate the preview, which it needs to run.' }));
        return;
      }
      setPhase(at);
      if (at === 'booting' || at === 'packages') output.current = '';
      if (at === 'failed') setState((s) => ({ ...s, building: false, error: text ?? 'The preview stopped.' }));
      else setState((s) => ({ ...s, error: null, building: at !== 'ready' }));
      if (at === 'ready' || at === 'failed') {
        activity.current?.done();
        activity.current = undefined;
      } else activity.current ??= startActivity('preview');
    };
    window.addEventListener('message', onMessage);
    return () => {
      window.removeEventListener('message', onMessage);
      activity.current?.done();
      activity.current = undefined;
    };
  }, [url, post]);

  // The whole draft first, then what changed in it.
  useEffect(() => {
    if (!url || !loaded || !listening) return;
    const send = () => {
      const files = useVfs.getState().snapshot();
      const before = sent.current;
      sent.current = files;
      const changed = Object.entries(files).filter(([path, text]) => before?.[path] !== text);
      const put = Object.fromEntries(changed.map(([path, text]) => [path, content(path, text)]));
      if (!before) {
        post({ dcms: 'files', files: put, script: BRIDGE_SCRIPT + ADDRESS_SCRIPT });
        return;
      }
      const remove = Object.keys(before).filter((path) => files[path] === undefined);
      if (changed.length + remove.length > 0) post({ dcms: 'change', put, remove });
    };
    if (!sent.current) {
      send();
      return;
    }
    const timer = setTimeout(send, DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [url, loaded, listening, rev, post]);

  const refresh = useCallback(() => {
    if (phase !== 'failed') {
      post({ dcms: 'reload' });
      return;
    }
    // From the start, with the packages it has.
    const files = useVfs.getState().snapshot();
    sent.current = files;
    post({ dcms: 'files', files: Object.fromEntries(Object.entries(files).map(([path, text]) => [path, content(path, text)])), script: BRIDGE_SCRIPT + ADDRESS_SCRIPT });
  }, [phase, post]);

  return { srcdoc: null, ...state, refresh, frame: { url: url ?? '', phase, attach } };
}
