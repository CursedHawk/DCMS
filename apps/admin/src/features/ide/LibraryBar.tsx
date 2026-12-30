import { ArrowLeft, BookOpen, FileCode, FolderOpen } from 'lucide-react';
import { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Button, toast } from '@dcms/ui';
import { useVfs } from '../site-source';
import { IdeCommandPalette } from './IdeCommandPalette';
import { codeAt, goBack, isLibraryTab, listPackage, openCode, openLibraries, openPackageFile, placeOf, versionAt } from './library';

/**
 * Lets go to definition open libraries while it is mounted, and says so above one: which package
 * and version is being read, the code behind its declarations, and its other files.
 */
export function LibraryBar({ packagesApi }: { packagesApi: string | undefined }) {
  const { t } = useTranslation();
  const activePath = useVfs((s) => (s.activeDiff ? null : s.activePath));
  const [busy, setBusy] = useState(false);
  const [browsing, setBrowsing] = useState<{ dir: string; files: string[] } | null>(null);

  useEffect(() => openLibraries(packagesApi, (e) => toast.error((e as Error).message)), [packagesApi]);

  if (!isLibraryTab(activePath)) return null;
  const place = placeOf(activePath);
  const version = place && versionAt(place.dir);
  const run = (work: () => Promise<unknown>) => {
    setBusy(true);
    work()
      .catch((e: Error) => toast.error(e.message))
      .finally(() => setBusy(false));
  };

  return (
    <div data-testid="library-bar" className="flex shrink-0 flex-wrap items-center gap-2 border-b bg-muted/50 px-3 py-1 text-xs text-muted-foreground">
      <BookOpen className="h-3.5 w-3.5 shrink-0" aria-hidden />
      <span className="min-w-0 flex-1 truncate">
        {t('ide.library.readOnly', { name: place ? `${place.name}${version ? ` ${version}` : ''}` : activePath })}
      </span>
      {packagesApi && place ? (
        <>
          {/\.d\.[cm]?ts$/.test(place.file) && codeAt(place.dir) ? (
            <Button
              size="sm"
              variant="ghost"
              disabled={busy}
              title={t('ide.library.showCodeHint')}
              onClick={() => run(async () => void ((await openCode(activePath)) || toast.message(t('ide.library.typesOnly', { name: place.name }))))}
            >
              <FileCode className="h-3.5 w-3.5" /> {t('ide.library.showCode')}
            </Button>
          ) : null}
          {version ? (
            <Button size="sm" variant="ghost" disabled={busy} onClick={() => run(async () => setBrowsing({ dir: place.dir, files: (await listPackage(place.dir)).files }))}>
              <FolderOpen className="h-3.5 w-3.5" /> {t('ide.library.browse')}
            </Button>
          ) : null}
        </>
      ) : null}
      <Button size="sm" variant="ghost" onClick={() => goBack(activePath)}>
        <ArrowLeft className="h-3.5 w-3.5" /> {t('ide.library.back')}
      </Button>
      <IdeCommandPalette
        open={browsing !== null}
        mode="files"
        onOpenChange={(open) => !open && setBrowsing(null)}
        files={browsing?.files ?? []}
        commands={[]}
        onOpenFile={(file) => run(() => openPackageFile(browsing!.dir, file))}
      />
    </div>
  );
}
