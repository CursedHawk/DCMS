import { useNavigate, useSearch } from '@tanstack/react-router';
import {
  ChevronRight,
  FileX,
  Folder,
  FolderInput,
  Image as ImageIcon,
  LayoutGrid,
  List,
  Search,
  Trash2,
  UploadCloud,
  X,
} from 'lucide-react';
import { useMemo, useState, type MouseEvent } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Button,
  CenteredSpinner,
  cn,
  DragArea,
  EmptyState,
  Input,
  LoadFailed,
  Page,
  PageHeader,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  toast,
  toastApiError,
  TourTarget,
  useCan,
  useConfirm,
  useDebounced,
  usePageTour,
} from '@dcms/ui';
import { Perm } from '../../lib/permissions';
import { useAiPageContext } from '../assistant/context';
import { dragPayload, rangeOf, useFolderDrop, type FolderDrop, type MediaDrag } from './dnd';
import { FolderRail } from './FolderRail';
import { MediaDetailDialog } from './MediaDetailDialog';
import { FileItem, FolderItem, type MediaView } from './MediaItems';
import { MediaUploader } from './MediaUploader';
import { MoveDialog } from './MoveDialog';
import { StorageMeter } from './StorageMeter';
import { childFolders, folderPath } from './tree';
import { useUploads } from './useUploads';
import {
  ROOT_FOLDER,
  type MediaCategory,
  type MediaFolder,
  formatSize,
  useDeleteAssets,
  useDeleteOriginals,
  useMediaFolders,
  useMediaPages,
  useMediaUsage,
  useMoveAssets,
  useMoveFolder,
} from './api';

const SORTS = {
  newest: { sort: 'created', dir: 'desc' },
  oldest: { sort: 'created', dir: 'asc' },
  nameAsc: { sort: 'name', dir: 'asc' },
  nameDesc: { sort: 'name', dir: 'desc' },
  largest: { sort: 'size', dir: 'desc' },
  smallest: { sort: 'size', dir: 'asc' },
} as const;
type SortKey = keyof typeof SORTS;
const SORT_KEYS = Object.keys(SORTS) as SortKey[];
const VIEWS: readonly MediaView[] = ['grid', 'list'];

/** How this browser last looked at the library. */
function useRemembered<T extends string>(key: string, values: readonly T[]): [T, (next: string) => void] {
  const [value, setValue] = useState<T>(() => {
    try {
      const saved = localStorage.getItem(key);
      return values.find((v) => v === saved) ?? values[0];
    } catch {
      return values[0]; // storage is blocked
    }
  });
  const set = (next: string) => {
    setValue(values.find((v) => v === next) ?? values[0]);
    try {
      localStorage.setItem(key, next);
    } catch {
      // Not remembered, then.
    }
  };
  return [value, set];
}

export function MediaPage() {
  const { t } = useTranslation();
  const confirm = useConfirm();
  const urlFolder = (useSearch({ strict: false }) as { folder?: unknown }).folder;
  const navigate = useNavigate();
  const [search, setSearch] = useState('');
  const [category, setCategory] = useState<MediaCategory | 'all'>('all');
  const [sort, setSort] = useRemembered('dcms.media.sort', SORT_KEYS);
  const [view, setView] = useRemembered('dcms.media.view', VIEWS);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  // Where a Shift selection reaches from: the last file picked.
  const [anchor, setAnchor] = useState<string | null>(null);
  const [detailId, setDetailId] = useState<string | null>(null);
  const [moving, setMoving] = useState<MediaDrag | null>(null);
  const [showUpload, setShowUpload] = useState(true);
  // A reader gets the library without the upload area: every way in (device, Drive) needs
  // media:write, and a drop zone that only ever answers 403 reads as a broken feature.
  const canWrite = useCan(Perm.MediaWrite);
  const uploads = useUploads();

  const folders = useMediaFolders();
  const usage = useMediaUsage();
  const move = useMoveAssets();
  const moveFolder = useMoveFolder();
  const del = useDeleteAssets();
  const delOriginals = useDeleteOriginals();
  const folderList = useMemo(() => folders.data ?? [], [folders.data]);

  // The open folder is in the address: a reload keeps it, and Back goes up the way you came.
  const folder =
    urlFolder === 'unfiled'
      ? ROOT_FOLDER
      : typeof urlFolder === 'string' && (folders.isLoading || folderList.some((f) => f.id === urlFolder))
        ? urlFolder
        : undefined;
  const clearSelection = () => {
    setSelected(new Set());
    setAnchor(null);
  };
  const openFolder = (id: string | undefined) => {
    clearSelection();
    void navigate({ to: '.', search: { folder: id === ROOT_FOLDER ? 'unfiled' : id } as never });
  };

  const query = useDebounced(search);
  const media = useMediaPages({
    folderId: folder,
    search: query,
    category: category === 'all' ? undefined : category,
    ...SORTS[sort],
  });
  const items = useMemo(() => media.data?.pages.flatMap((p) => p.items) ?? [], [media.data]);
  const total = media.data?.pages[0]?.total ?? 0;
  const path = folderPath(folderList, folder);

  // "All media" shows the top-level folders; inside a folder you see what it holds. Unfiled is by
  // definition folder-less, and a search or a type answers with files alone.
  const folderTiles =
    folder === ROOT_FOLDER || search.trim() || category !== 'all' ? [] : childFolders(folderList, folder ?? null);

  /*
   * The selection, minus anything no longer on screen after a folder switch or a filter change.
   *
   * <b>Memoised, and it has to be.</b> This array is handed to `useAiPageContext` below, whose
   * effect calls `setPage` on the provider that renders this page. A fresh array on every render
   * makes the memo below fresh, which makes the effect re-run, which sets state above, which
   * re-renders this — an unbounded loop that React ends with "Maximum update depth exceeded"
   * (minified: error #185). The page then renders nothing but the error boundary.
   */
  const activeSelection = useMemo(() => {
    const visibleIds = new Set(items.map((a) => a.id));
    return [...selected].filter((id) => visibleIds.has(id));
  }, [items, selected]);

  const pick = (id: string, event: MouseEvent) => {
    const ids = items.map((a) => a.id);
    setSelected((prev) => {
      const next = new Set(prev);
      if (event.shiftKey) for (const each of rangeOf(ids, anchor, id)) next.add(each);
      else if (!next.delete(id)) next.add(id);
      return next;
    });
    setAnchor(id);
  };

  /** Moves what is not there yet, and offers the way back: to wherever each file came from. */
  const moveFiles = async (ids: string[], folderId: string | null) => {
    const from = new Map<string | null, string[]>();
    for (const a of items) {
      const home = a.folderId ?? null;
      if (ids.includes(a.id) && home !== folderId) from.set(home, [...(from.get(home) ?? []), a.id]);
    }
    const leaving = [...from.values()].flat();
    if (leaving.length === 0) return;
    try {
      await move.mutateAsync({ ids: leaving, folderId });
      clearSelection();
      toast.success(t('media.movedCount', { count: leaving.length }), {
        action: {
          label: t('media.undo'),
          onClick: () =>
            void Promise.all([...from].map(([home, back]) => move.mutateAsync({ ids: back, folderId: home }))).catch((e) =>
              toastApiError(e, t),
            ),
        },
      });
    } catch (e) {
      toastApiError(e, t);
    }
  };

  const moveTreeFolder = async (id: string, parentId: string | null) => {
    const moved = folderList.find((f) => f.id === id);
    if (!moved) return;
    try {
      await moveFolder.mutateAsync({ id, parentId });
      toast.success(t('media.movedFolder', { name: moved.name }), {
        action: {
          label: t('media.undo'),
          onClick: () => moveFolder.mutate({ id, parentId: moved.parentId }, { onError: (e) => toastApiError(e, t) }),
        },
      });
    } catch (e) {
      toastApiError(e, t);
    }
  };

  const moveTo = (what: MediaDrag, folderId: string | null) =>
    void (what.kind === 'files' ? moveFiles(what.ids, folderId) : moveTreeFolder(what.id, folderId));

  /** Files dropped on a folder: its progress shows in the upload area, so that has to be open. */
  const uploadTo = (files: File[], folderId: string | null) => {
    setShowUpload(true);
    uploads.upload(files, folderId);
  };

  /*
   * This page's tour.
   *
   * Memoised on the translation function: passing a fresh array every render would reset the
   * tour whenever anything on the page changed, including typing in the search box.
   */
  usePageTour(
    useMemo(
      () => [
        {
          target: 'media.rail',
          title: t('media.tour.railTitle'),
          body: t('media.tour.railBody'),
          placement: 'right' as const,
        },
        {
          target: 'media.upload',
          title: t('media.tour.uploadTitle'),
          body: t('media.tour.uploadBody'),
        },
        { target: 'media.grid', title: t('media.tour.gridTitle'), body: t('media.tour.gridBody') },
        {
          target: 'media.usage',
          title: t('media.tour.usageTitle'),
          body: t('media.tour.usageBody'),
          placement: 'right' as const,
        },
      ],
      [t],
    ),
  );

  const bulkDelete = async () => {
    if (activeSelection.length === 0) return;
    if (!(await confirm({ title: t('media.deleteManyConfirm', { count: activeSelection.length }), destructive: true }))) return;
    del.mutate(activeSelection, {
      onSuccess: clearSelection,
      onError: () => toast.error(t('errors.generic')),
    });
  };

  // Only what the server will take: the button counts the selected files whose originals have a
  // web copy to stand in for them, and sends only those.
  const originalsToDelete = useMemo(() => {
    const picked = new Set(activeSelection);
    return items.filter((a) => picked.has(a.id) && a.canDeleteOriginal);
  }, [items, activeSelection]);

  const bulkDeleteOriginals = async () => {
    if (originalsToDelete.length === 0) return;
    const size = formatSize(originalsToDelete.reduce((sum, a) => sum + a.sizeBytes, 0));
    if (!(await confirm({ title: t('media.deleteOriginalsConfirm', { count: originalsToDelete.length, size }), destructive: true }))) return;
    delOriginals.mutate(
      originalsToDelete.map((a) => a.id),
      {
        onSuccess: (r) => {
          toast.success(t('media.originalsDeleted', { count: r.deleted, size: formatSize(r.freedBytes) }));
          clearSelection();
        },
        onError: (e) => toastApiError(e, t),
      },
    );
  };

  const currentFolderName =
    folder === ROOT_FOLDER ? t('media.folders.unfiled') : (path.at(-1)?.name ?? t('media.folders.all'));

  /* What the assistant is told the reader is looking at. Memoised, or it re-registers on
     every keystroke in the search box. */
  useAiPageContext(
    useMemo(
      () => ({
        area: 'media',
        summary: currentFolderName
          ? `the media library, in the "${currentFolderName}" folder`
          : 'the media library',
        selection: activeSelection,
      }),
      [currentFolderName, activeSelection],
    ),
  );

  const hasSelection = activeSelection.length > 0;

  return (
    <Page>
      <PageHeader
        title={t('media.title')}
        description={t('media.subtitle')}
        actions={
          canWrite ? (
            <Button
              variant={showUpload ? 'secondary' : 'default'}
              onClick={() => setShowUpload((s) => !s)}
            >
              <UploadCloud className="h-4 w-4" /> {t('media.upload')}
            </Button>
          ) : null
        }
      />

      <div className="mb-5">
        <TourTarget id="media.usage">
          <StorageMeter usage={usage.data} isLoading={usage.isLoading} />
        </TourTarget>
      </div>

      <DragArea<MediaDrag, FolderDrop>
        onDrop={(what, { folderId }) => moveTo(what, folderId)}
        overlay={(what) => (
          <span className="flex w-max max-w-60 items-center gap-2 rounded-md border bg-card px-3 py-2 text-sm font-medium shadow-lg">
            {what.kind === 'folder' ? <Folder className="h-4 w-4 shrink-0" /> : <ImageIcon className="h-4 w-4 shrink-0" />}
            <span className="truncate">
              {what.kind === 'folder'
                ? folderList.find((f) => f.id === what.id)?.name
                : what.ids.length === 1
                  ? items.find((a) => a.id === what.ids[0])?.fileName
                  : t('media.folders.itemCount', { count: what.ids.length })}
            </span>
          </span>
        )}
      >
        <div className="grid grid-cols-1 gap-6 lg:grid-cols-[220px_minmax(0,1fr)]">
          <aside className="lg:sticky lg:top-6 lg:self-start">
            {folders.isLoading ? (
              <CenteredSpinner />
            ) : (
              <TourTarget id="media.rail">
                <FolderRail
                  folders={folderList}
                  value={folder}
                  onSelect={openFolder}
                  totalCount={usage.data?.assetCount ?? 0}
                  canWrite={canWrite}
                  onFiles={uploadTo}
                  onMoveFolder={(id) => setMoving({ kind: 'folder', id })}
                />
              </TourTarget>
            )}
          </aside>

          <section className="flex min-w-0 flex-col gap-4">
            {canWrite && showUpload ? (
              <TourTarget id="media.upload">
                <MediaUploader uploads={uploads} folderId={folder && folder !== ROOT_FOLDER ? folder : null} />
              </TourTarget>
            ) : null}

            {/* Toolbar: title of current view + search, or the bulk-action bar. */}
            {hasSelection ? (
              <div className="flex flex-wrap items-center gap-2 rounded-lg border bg-accent/40 px-3 py-2">
                <span className="text-sm font-medium">
                  {t('media.selectedCount', { count: activeSelection.length })}
                </span>
                <div className="ml-auto flex flex-wrap items-center gap-2">
                  {canWrite ? (
                    <Button size="sm" variant="outline" onClick={() => setMoving({ kind: 'files', ids: activeSelection })}>
                      <FolderInput className="h-4 w-4" /> {t('media.moveTo')}
                    </Button>
                  ) : null}
                  {canWrite && originalsToDelete.length > 0 ? (
                    <Button size="sm" variant="outline" onClick={bulkDeleteOriginals} disabled={delOriginals.isPending}>
                      <FileX className="h-4 w-4" /> {t('media.deleteOriginals', { count: originalsToDelete.length })}
                    </Button>
                  ) : null}
                  {canWrite ? (
                    <Button size="sm" variant="destructive" onClick={bulkDelete} disabled={del.isPending}>
                      <Trash2 className="h-4 w-4" /> {t('common.delete')}
                    </Button>
                  ) : null}
                  <Button size="sm" variant="ghost" onClick={clearSelection} aria-label={t('media.clearSelection')}>
                    <X className="h-4 w-4" />
                  </Button>
                </div>
              </div>
            ) : (
              <div className="flex flex-wrap items-center justify-between gap-2">
                <FolderPathNav
                  path={path}
                  name={currentFolderName}
                  count={total}
                  folders={folderList}
                  onOpen={openFolder}
                  onFiles={uploadTo}
                  canWrite={canWrite}
                />
                <div className="flex min-w-0 flex-1 flex-wrap items-center justify-end gap-2">
                  <div className="relative w-full min-w-40 max-w-xs flex-1">
                    <Search className="pointer-events-none absolute left-2.5 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
                    <Input
                      value={search}
                      onChange={(e) => setSearch(e.target.value)}
                      placeholder={t('media.searchPlaceholder')}
                      aria-label={t('media.searchPlaceholder')}
                      className="h-9 pl-8"
                    />
                  </div>
                  <Select value={category} onValueChange={(v) => setCategory(v as MediaCategory | 'all')}>
                    <SelectTrigger className="h-9 w-auto" aria-label={t('media.detail.type')}>
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectItem value="all">{t('media.allTypes')}</SelectItem>
                      {(['Image', 'Video', 'Audio', 'File'] as const).map((c) => (
                        <SelectItem key={c} value={c}>
                          {t(`media.category.${c}`)}
                        </SelectItem>
                      ))}
                    </SelectContent>
                  </Select>
                  <Select value={sort} onValueChange={setSort}>
                    <SelectTrigger className="h-9 w-auto" aria-label={t('media.sortBy')}>
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      {SORT_KEYS.map((key) => (
                        <SelectItem key={key} value={key}>
                          {t(`media.sort.${key}`)}
                        </SelectItem>
                      ))}
                    </SelectContent>
                  </Select>
                  <Button
                    size="icon"
                    variant="outline"
                    className="h-9 w-9"
                    onClick={() => setView(view === 'grid' ? 'list' : 'grid')}
                    aria-label={t(view === 'grid' ? 'media.showList' : 'media.showGrid')}
                    title={t(view === 'grid' ? 'media.showList' : 'media.showGrid')}
                  >
                    {view === 'grid' ? <List className="h-4 w-4" /> : <LayoutGrid className="h-4 w-4" />}
                  </Button>
                </div>
              </div>
            )}

            {media.isLoading ? (
              <CenteredSpinner />
            ) : media.isError ? (
              <LoadFailed onRetry={() => void media.refetch()} />
            ) : items.length > 0 || folderTiles.length > 0 ? (
              <TourTarget id="media.grid">
                <div
                  className={
                    view === 'grid' ? 'grid grid-cols-2 gap-3 sm:grid-cols-3 xl:grid-cols-4' : 'grid grid-cols-1 gap-1.5'
                  }
                >
                  {folderTiles.map((f) => (
                    <FolderItem
                      key={f.id}
                      folder={f}
                      folders={folderList}
                      view={view}
                      onOpen={() => openFolder(f.id)}
                      onFiles={uploadTo}
                      canWrite={canWrite}
                    />
                  ))}
                  {items.map((a) => (
                    <FileItem
                      key={a.id}
                      asset={a}
                      view={view}
                      selected={selected.has(a.id)}
                      dragIds={dragPayload(a.id, selected)}
                      onOpen={() => setDetailId(a.id)}
                      onPick={(event) => pick(a.id, event)}
                      canWrite={canWrite}
                    />
                  ))}
                </div>
                {media.hasNextPage ? (
                  <div className="mt-4 flex justify-center">
                    <Button variant="outline" size="sm" disabled={media.isFetchingNextPage} onClick={() => void media.fetchNextPage()}>
                      {media.isFetchingNextPage ? t('common.loading') : t('content.loadMore')}
                    </Button>
                  </div>
                ) : null}
              </TourTarget>
            ) : (
              <EmptyState
                icon={ImageIcon}
                title={query || category !== 'all' ? t('media.noResults') : t('media.emptyTitle')}
                description={query || category !== 'all' ? t('media.noResultsHint') : t('media.dropHere')}
              />
            )}
          </section>
        </div>
      </DragArea>

      <MoveDialog moving={moving} folders={folderList} onClose={() => setMoving(null)} onMove={moveTo} />
      <MediaDetailDialog
        assetId={detailId}
        folders={folderList}
        onOpenChange={(open) => !open && setDetailId(null)}
        onDeleted={() => setDetailId(null)}
      />
    </Page>
  );
}

/** Where you are in the tree. Every step up is a way back, and a place to drop things. */
function FolderPathNav({
  path,
  name,
  count,
  ...rest
}: {
  path: MediaFolder[];
  name: string;
  count: number;
  folders: MediaFolder[];
  onOpen: (id: string | undefined) => void;
  onFiles: (files: File[], folderId: string | null) => void;
  canWrite: boolean;
}) {
  const { t } = useTranslation();
  return (
    <nav aria-label={t('media.folders.path')} className="flex min-w-0 max-w-full flex-wrap items-center gap-1 text-sm">
      {path.length > 0 ? <PathStep id={null} label={t('media.folders.all')} {...rest} /> : null}
      {path.slice(0, -1).map((f) => (
        <PathStep key={f.id} id={f.id} label={f.name} {...rest} />
      ))}
      <h2 className="min-w-0 truncate font-semibold">
        {name}
        <span className="ml-2 font-normal text-muted-foreground">{count}</span>
      </h2>
    </nav>
  );
}

function PathStep({
  id,
  label,
  folders,
  onOpen,
  onFiles,
  canWrite,
}: {
  id: string | null;
  label: string;
  folders: MediaFolder[];
  onOpen: (id: string | undefined) => void;
  onFiles: (files: File[], folderId: string | null) => void;
  canWrite: boolean;
}) {
  const { ref, over, handlers } = useFolderDrop({ id: `path:${id}`, folderId: id, folders, onFiles, disabled: !canWrite });
  return (
    <>
      <button
        ref={ref}
        type="button"
        onClick={() => onOpen(id ?? undefined)}
        {...handlers}
        className={cn('max-w-40 truncate rounded px-1 py-0.5 text-muted-foreground hover:text-foreground', over && 'ring-2 ring-primary')}
      >
        {label}
      </button>
      <ChevronRight className="h-3.5 w-3.5 shrink-0 text-muted-foreground" aria-hidden />
    </>
  );
}
