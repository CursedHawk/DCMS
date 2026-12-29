import { useEffect } from 'react';
import { setupMonaco } from '../../site-source/monaco-setup';
import { holdTypeErrors } from '../../site-source/typeMarkers';
import { useVfs } from '../../site-source/vfs';
import { siteTypeLibs } from './siteTypes';

/** Keeps the open editors' type checker on the site's packages while `siteId` is set. */
export function useSiteTypes(siteId: string | undefined): void {
  const manifest = useVfs((s) => (siteId ? s.files['package.json'] : undefined));
  const lock = useVfs((s) => (siteId ? s.files['package-lock.json'] : undefined));
  useEffect(() => {
    if (!siteId) return;
    let disposed = false;
    const release = holdTypeErrors();
    const added: { dispose(): void }[] = [];
    const files = { ...(manifest ? { 'package.json': manifest } : {}), ...(lock ? { 'package-lock.json': lock } : {}) };
    // package.json is typed in like any file: wait for a pause.
    const timer = setTimeout(() => {
      void siteTypeLibs(siteId, files).then((libs) => {
        if (disposed) return;
        const ts = setupMonaco().languages.typescript;
        for (const lib of libs) {
          added.push(ts.typescriptDefaults.addExtraLib(lib.content, lib.path));
          if (lib.path.startsWith('file:///node_modules/@types/react')) added.push(ts.javascriptDefaults.addExtraLib(lib.content, lib.path));
        }
      }).finally(release);
    }, 300);
    return () => {
      disposed = true;
      release();
      clearTimeout(timer);
      for (const lib of added) lib.dispose();
    };
  }, [siteId, manifest, lock]);
}
