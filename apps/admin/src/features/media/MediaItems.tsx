import { Check, Folder } from 'lucide-react';
import type { MouseEvent } from 'react';
import { useTranslation } from 'react-i18next';
import { Badge, cn, useDragSource } from '@dcms/ui';
import { formatDate, formatSize, type MediaAsset, type MediaFolder, type MediaStatus } from './api';
import { selectsMore, useMovableFolder, type MediaDrag } from './dnd';
import { MediaThumb } from './MediaThumb';
import { categoryMeta } from './StorageMeter';

export type MediaView = 'grid' | 'list';

const statusTone: Record<MediaStatus, 'success' | 'warning' | 'destructive' | 'secondary'> = {
  Ready: 'success',
  Processing: 'warning',
  Uploaded: 'secondary',
  Failed: 'destructive',
};

/** A folder among the files, so the library browses like a file manager and not only through the tree. */
export function FolderItem({
  folder,
  folders,
  view,
  onOpen,
  onFiles,
  canWrite,
}: {
  folder: MediaFolder;
  folders: MediaFolder[];
  view: MediaView;
  onOpen: () => void;
  onFiles: (files: File[], folderId: string | null) => void;
  canWrite: boolean;
}) {
  const { t } = useTranslation();
  const { ref, over, handlers, dragging } = useMovableFolder({
    id: `tile:${folder.id}`,
    folderId: folder.id,
    folders,
    onFiles,
    disabled: !canWrite,
  });
  const count = t('media.folders.itemCount', { count: folder.assetCount });
  return (
    <button
      ref={ref}
      type="button"
      onClick={onOpen}
      {...handlers}
      className={cn(
        'border bg-card text-left transition-shadow hover:border-primary/50',
        view === 'grid'
          ? 'flex flex-col items-start gap-3 rounded-lg p-4 hover:shadow-md'
          : 'flex w-full items-center gap-3 rounded-md px-3 py-2 text-sm',
        over && 'border-primary ring-2 ring-primary/40',
        dragging && 'opacity-50',
      )}
    >
      {view === 'grid' ? (
        <>
          <span className="flex h-12 w-12 items-center justify-center rounded-lg bg-accent text-accent-foreground">
            <Folder className="h-6 w-6" />
          </span>
          <span className="min-w-0 w-full">
            <span className="block truncate text-sm font-medium" title={folder.name}>
              {folder.name}
            </span>
            <span className="block text-2xs text-muted-foreground">{count}</span>
          </span>
        </>
      ) : (
        <>
          <Folder className="h-5 w-5 shrink-0 text-muted-foreground" />
          <span className="min-w-0 flex-1 truncate font-medium">{folder.name}</span>
          <span className="shrink-0 text-xs text-muted-foreground">{count}</span>
        </>
      )}
    </button>
  );
}

/** One file, as a card or as a row. A press opens it; with Ctrl, Cmd or Shift it selects instead. */
export function FileItem({
  asset: a,
  view,
  selected,
  dragIds,
  onOpen,
  onPick,
  canWrite,
}: {
  asset: MediaAsset;
  view: MediaView;
  selected: boolean;
  /** What a drag of this file carries: it, or the selection it is part of. */
  dragIds: string[];
  onOpen: () => void;
  onPick: (event: MouseEvent) => void;
  canWrite: boolean;
}) {
  const { t } = useTranslation();
  const { ref, dragging } = useDragSource<MediaDrag>({
    id: `file:${a.id}`,
    data: { kind: 'files', ids: dragIds },
    disabled: !canWrite,
  });
  const CatIcon = categoryMeta[a.category].icon;
  const press = (event: MouseEvent) => (selectsMore(event) ? onPick(event) : onOpen());

  const tick = (
    <button
      type="button"
      onClick={onPick}
      aria-label={t('media.select')}
      aria-pressed={selected}
      className={cn(
        'z-10 flex h-5 w-5 shrink-0 items-center justify-center rounded border bg-background/90 transition-opacity focus-visible:opacity-100',
        view === 'grid' && 'absolute left-2 top-2',
        selected
          ? 'border-primary bg-primary text-primary-foreground opacity-100'
          : view === 'grid' && 'can-hover:opacity-0 group-hover:opacity-100',
      )}
    >
      {selected ? <Check className="h-3.5 w-3.5" /> : null}
    </button>
  );
  const status = (
    <Badge tone={statusTone[a.status]} className="text-2xs">
      {t(`media.${a.status.toLowerCase()}`, a.status)}
    </Badge>
  );

  if (view === 'list') {
    return (
      <div
        ref={ref}
        className={cn(
          'group flex select-none items-center gap-3 rounded-md border bg-card px-3 py-1.5 text-sm hover:border-primary/50',
          selected && 'ring-2 ring-primary',
          dragging && 'opacity-50',
        )}
      >
        {tick}
        <button type="button" onClick={press} className="flex min-w-0 flex-1 items-center gap-3 text-left">
          <span className="h-9 w-9 shrink-0 overflow-hidden rounded [&_svg]:h-4 [&_svg]:w-4">
            <MediaThumb id={a.id} category={a.category} status={a.status} />
          </span>
          <span className="min-w-0 flex-1 truncate font-medium" title={a.fileName}>
            {a.fileName}
          </span>
        </button>
        <span className="hidden shrink-0 sm:block">{status}</span>
        <span className="hidden w-24 shrink-0 text-right text-xs text-muted-foreground md:block">{formatDate(a.createdAt)}</span>
        <span className="w-16 shrink-0 text-right text-xs tabular-nums text-muted-foreground">{formatSize(a.sizeBytes)}</span>
      </div>
    );
  }

  const saved =
    a.variantBytes > 0 && a.variantBytes < a.sizeBytes ? Math.round((1 - a.variantBytes / a.sizeBytes) * 100) : 0;
  return (
    <div
      ref={ref}
      className={cn(
        'group relative select-none overflow-hidden rounded-lg border bg-card transition-shadow hover:shadow-md',
        selected && 'ring-2 ring-primary',
        dragging && 'opacity-50',
      )}
    >
      {tick}
      <button type="button" onClick={press} aria-label={a.fileName} className="block aspect-square w-full overflow-hidden">
        <MediaThumb id={a.id} category={a.category} status={a.status} />
      </button>
      <div className="space-y-1 p-2.5">
        <p className="flex items-center gap-1 truncate text-xs font-medium" title={a.fileName}>
          <CatIcon className="h-3 w-3 shrink-0 text-muted-foreground" />
          <span className="truncate">{a.fileName}</span>
        </p>
        <div className="flex items-center justify-between text-2xs text-muted-foreground">
          <span>{formatDate(a.createdAt)}</span>
          <span className="tabular-nums">{formatSize(a.sizeBytes)}</span>
        </div>
        <div className="flex items-center justify-between">
          {status}
          {saved > 0 ? (
            <span className="text-2xs font-medium text-success-foreground" title={t('media.optimizedHint')}>
              −{saved}%
            </span>
          ) : null}
        </div>
      </div>
    </div>
  );
}
