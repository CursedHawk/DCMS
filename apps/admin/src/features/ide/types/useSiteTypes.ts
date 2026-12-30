import { useEffect } from 'react';
import { registerAngularTemplates } from '../../site-source/angularTemplates';
import { hasAngularService } from '../../site-source/framework';
import { setupMonaco } from '../../site-source/monaco-setup';
import { holdTypeErrors } from '../../site-source/typeMarkers';
import { useVfs } from '../../site-source/vfs';
import { refreshLibraries } from '../library';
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
          added.push(ts.typescriptDefaults.addExtraLib(lib.content, lib.path), ts.javascriptDefaults.addExtraLib(lib.content, lib.path));
        }
        refreshLibraries();
      }).finally(release);
    }, 300);
    return () => {
      disposed = true;
      release();
      clearTimeout(timer);
      for (const lib of added) lib.dispose();
    };
  }, [siteId, manifest, lock]);

  const angular = manifest !== undefined && hasAngularService({ 'package.json': manifest });
  useEffect(() => (angular ? registerAngularTemplates(setupMonaco()) : undefined), [angular]);
}
