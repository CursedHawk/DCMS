// The ESM build: the package's main entry is CommonJS, which Vite's dev server (deps excluded from
// pre-bundling, see vite.config.ts) hands over untranslated, and `initialize` is then undefined.
import * as esbuild from 'esbuild-wasm/esm/browser.js';
import wasmURL from 'esbuild-wasm/esbuild.wasm?url';
import { angularBuild, isAngular } from '../../site-source/framework';
import { arrivals, collectCss, NG_ENTRY, resolveRelative, stylesheets, vfsPlugin, type PackageStyles } from './vfsPlugin';

// In-browser bundler for the live preview. It transpiles + bundles the Mode B
// project entirely client-side: local files come from the posted file map;
// bare imports (react, @mui/*, …) are fetched from esm.sh at the versions the site
// locks (packages.ts), so preview behaviour tracks the production build.
// This is single-threaded WASM — no SharedArrayBuffer / COOP-COEP required.

interface BuildRequest {
  id: number;
  files: Record<string, string>;
  entry: string;
  versions: Record<string, string>;
  /** Base URL baked into import.meta.env.VITE_API_BASE_URL so the site's API
   *  client hits the same-origin preview proxy (real, sandboxed tenant data). */
  previewBaseUrl?: string;
}
interface BuildResponse {
  id: number;
  ok: boolean;
  js?: string;
  css?: string;
  /** True when the collected CSS drives Tailwind (compiled in-browser at preview time). */
  usesTailwind?: boolean;
  /** The joined error text, kept as it was for the preview pane's overlay. */
  error?: string;
  /**
   * Every message esbuild reported, with its location intact — errors on a failed build, and
   * warnings on a successful one, which used to be discarded entirely. See `problems.ts`.
   */
  messages?: EsbuildMessage[];
  warnings?: EsbuildMessage[];
  /**
   * The bundler itself could not start (esbuild-wasm failed to initialise). Nothing was built, so
   * nothing is known about the code: an agent's gate reads this as "not checked", never as a
   * broken build to spend repair turns on.
   */
  unavailable?: boolean;
}

/** Said while a build runs: how many package files it has fetched. It has no `id`, so nothing takes it for an answer. */
interface BuildProgress {
  id?: undefined;
  fetched: number;
}

/** Structurally what esbuild's `Message` is, narrowed to what survives postMessage. */
type EsbuildMessage = import('./problems').EsbuildMessage;

let ready: Promise<void> | null = null;

function init(): Promise<void> {
  ready ??= esbuild.initialize({ wasmURL, worker: false });
  return ready;
}

self.onmessage = async (e: MessageEvent<BuildRequest>) => {
  const { id, files, entry, versions, previewBaseUrl } = e.data;
  const respond = (r: BuildResponse) => (self as unknown as Worker).postMessage(r);
  const importMetaEnv = JSON.stringify({
    MODE: 'development',
    DEV: true,
    PROD: false,
    SSR: false,
    BASE_URL: '/',
    VITE_API_BASE_URL: previewBaseUrl ?? '',
  });
  try {
    await init();
  } catch (err) {
    const text = `The bundler could not start: ${String((err as Error)?.message ?? err)}`;
    respond({ id, ok: false, unavailable: true, error: text, messages: [{ text }], warnings: [] });
    return;
  }
  try {
    let count = 0;
    arrivals.onFile = () => self.postMessage({ fetched: ++count } satisfies BuildProgress);
    const styles: PackageStyles = new Map();
    const ng = isAngular(files) ? angularBuild(files) : undefined;
    const angular = ng && {
      ...ng,
      compiler: await (await import('./angular')).angularCompiler(
        files,
        (importer, spec) => resolveRelative(importer, spec, files),
        // Each component has its own copy of what it imports.
        (path) => stylesheets(files, versions).inline(path),
      ),
    };
    const result = await esbuild.build({
      entryPoints: [angular ? NG_ENTRY : entry],
      bundle: true,
      write: false,
      format: 'esm',
      jsx: 'automatic',
      jsxImportSource: 'react',
      target: 'es2020',
      sourcemap: false,
      plugins: [vfsPlugin(files, versions, styles, angular)],
      define: {
        'process.env.NODE_ENV': '"development"',
        // Vite normally substitutes import.meta.env at build time; esbuild does
        // not, so a site reading import.meta.env.VITE_* would throw at runtime.
        // Provide the base shape + the preview API base; unknown VITE_* keys read
        // as undefined, which site code guards with `?? default`.
        'import.meta.env': importMetaEnv,
      },
    });
    let js = '';
    for (const out of result.outputFiles ?? []) {
      if (!out.path.endsWith('.css')) js += out.text;
    }
    const { css, usesTailwind } = await collectCss(files, versions, styles, ng?.styles);
    // A build can succeed and still have something to say. These were thrown away before, so
    // an unused import or a suspicious `==` was reported to nobody.
    respond({ id, ok: true, js, css, usesTailwind, warnings: asMessages(result.warnings) });
  } catch (err) {
    const errors =
      err && typeof err === 'object' && 'errors' in err
        ? asMessages((err as { errors: unknown[] }).errors)
        : [{ text: String((err as Error)?.message ?? err) }];

    respond({
      id,
      ok: false,
      // Kept exactly as it was: the preview pane's overlay reads this, and a build failure
      // must keep saying what went wrong even where nothing consumes the structured form.
      error: errors.map((e) => e.text).join('\n'),
      messages: errors,
      warnings: [],
    });
  }
};

/**
 * esbuild's messages, stripped to what can cross a worker boundary.
 *
 * <p>`postMessage` uses structured clone, which throws on anything holding a function — and
 * esbuild's `Message` carries `notes` with nested objects that have varied between versions.
 * Copying the four fields that are read is both smaller and immune to that.</p>
 */
function asMessages(raw: readonly unknown[] | undefined): EsbuildMessage[] {
  return (raw ?? []).map((entry) => {
    const m = entry as { text?: unknown; location?: Record<string, unknown> | null };
    const location = m.location;
    return {
      text: typeof m.text === 'string' ? m.text : String(m.text ?? 'Build failed'),
      location: location
        ? {
            file: typeof location.file === 'string' ? location.file : undefined,
            line: typeof location.line === 'number' ? location.line : undefined,
            column: typeof location.column === 'number' ? location.column : undefined,
            lineText: typeof location.lineText === 'string' ? location.lineText : undefined,
          }
        : null,
    };
  });
}

export type { BuildProgress, BuildRequest, BuildResponse };
