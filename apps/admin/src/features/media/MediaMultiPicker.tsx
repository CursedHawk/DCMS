import { ArrowLeft, ArrowRight, ImagePlus, Layers, X } from 'lucide-react';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  arrayMove,
  Button,
  CenteredSpinner,
  cn,
  Dialog,
  DialogContent,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  Input,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  SortableList,
  toastApiError,
  useDebounced,
} from '@dcms/ui';
import { FolderSelectItems } from './FolderSelectItems';
import { MediaThumb } from './MediaThumb';
import { MediaUploader } from './MediaUploader';
import { fetchAllMedia, ROOT_FOLDER, type MediaCategory, type MediaListQuery, useMediaFolders, useMediaPages } from './api';

/**
 * Form field that picks an *ordered* list of media asset ids from the library
 * (e.g. a gallery's images). Selection is toggled in a dialog; whole folders can
 * be added at once ("point this at a folder"). Bound value is a string[] of ids.
 */
export function MediaMultiPicker({
  value,
  onChange,
  category = 'Image',
}: {
  value?: string[];
  onChange: (ids: string[]) => void;
  category?: MediaCategory;
}) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const [folder, setFolder] = useState<string>('all');
  const [search, setSearch] = useState('');
  const query: MediaListQuery = { folderId: folder === 'all' ? undefined : folder, category, search: useDebounced(search) };
  const media = useMediaPages(query);
  const folders = useMediaFolders();

  const ids = value ?? [];
  const items = media.data?.pages.flatMap((p) => p.items) ?? [];
  const byId = new Map(items.map((a) => [a.id, a]));

  // Several files can finish uploading before this renders again, and a whole folder takes a while
  // to read: both add to the list as it is by then.
  const latest = useRef(ids);
  latest.current = ids;
  const add = (more: string[]) => {
    const next = [...new Set([...latest.current, ...more])];
    if (next.length === latest.current.length) return;
    latest.current = next;
    onChange(next);
  };

  const toggle = (id: string) =>
    onChange(ids.includes(id) ? ids.filter((x) => x !== id) : [...ids, id]);
  const remove = (id: string) => onChange(ids.filter((x) => x !== id));
  const move = (from: number, to: number) => onChange(arrayMove(ids, from, to));

  // "Serve a whole folder": every file that matches, not only the pages loaded so far.
  const [adding, setAdding] = useState(false);
  const addAllInView = async () => {
    setAdding(true);
    try {
      add((await fetchAllMedia(query)).map((a) => a.id));
    } catch (e) {
      toastApiError(e, t);
    } finally {
      setAdding(false);
    }
  };

  const inView = folder === 'all' ? null : folder;

  return (
    <div className="space-y-2">
      {ids.length > 0 ? (
        <SortableList
          items={ids}
          getId={(id) => id}
          getLabel={(id, i) => byId.get(id)?.fileName ?? t('dnd.item', { position: i + 1 })}
          onMove={move}
          className="flex flex-wrap gap-2"
          itemClassName="group relative h-20 w-20 overflow-hidden rounded-md border bg-muted"
        >
          {(id, handle, i) => {
            const a = byId.get(id);
            return (
              <>
                <MediaThumb id={id} category={a?.category ?? 'Image'} status={a?.status} />
                <button
                  type="button"
                  aria-label="remove"
                  onClick={() => remove(id)}
                  className="absolute right-0 top-0 rounded-bl bg-background/80 p-0.5 hover:bg-background"
                >
                  <X className="h-3 w-3" />
                </button>
                <div className="absolute inset-x-0 bottom-0 flex items-center justify-between bg-background/80 can-hover:opacity-0 transition focus-within:opacity-100 group-hover:opacity-100">
                  <button
                    type="button"
                    aria-label="move left"
                    onClick={() => move(i, i - 1)}
                    disabled={i === 0}
                    className="p-0.5 disabled:opacity-30"
                  >
                    <ArrowLeft className="h-3 w-3" />
                  </button>
                  {handle}
                  <button
                    type="button"
                    aria-label="move right"
                    onClick={() => move(i, i + 1)}
                    disabled={i === ids.length - 1}
                    className="p-0.5 disabled:opacity-30"
                  >
                    <ArrowRight className="h-3 w-3" />
                  </button>
                </div>
              </>
            );
          }}
        </SortableList>
      ) : (
        <p className="text-xs text-muted-foreground">{t('media.noImages')}</p>
      )}

      <Button type="button" variant="outline" size="sm" onClick={() => setOpen(true)}>
        <ImagePlus className="h-4 w-4" />
        {ids.length > 0 ? t('media.imagesCount', { count: ids.length }) : t('media.addImages')}
      </Button>

      <Dialog open={open} onOpenChange={setOpen}>
        <DialogContent wide>
          <DialogHeader>
            <DialogTitle>{t('media.addImages')}</DialogTitle>
          </DialogHeader>

          <div className="flex flex-wrap items-center gap-2">
            <Select value={folder} onValueChange={setFolder}>
              <SelectTrigger className="h-8 w-48">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="all">{t('media.folders.all')}</SelectItem>
                <SelectItem value={ROOT_FOLDER}>{t('media.folders.unfiled')}</SelectItem>
                <FolderSelectItems folders={folders.data ?? []} />
              </SelectContent>
            </Select>
            <Input
              value={search}
              onChange={(e) => setSearch(e.target.value)}
              placeholder={t('media.searchPlaceholder')}
              aria-label={t('media.searchPlaceholder')}
              className="h-8 min-w-0 flex-1"
            />
            <Button type="button" size="sm" variant="secondary" onClick={() => void addAllInView()} disabled={items.length === 0 || adding}>
              <Layers className="h-4 w-4" />
              {inView ? t('media.addFolder') : t('media.addAll')}
            </Button>
          </div>

          <div className="mb-1">
            <MediaUploader
              folderId={folder !== 'all' && folder !== ROOT_FOLDER ? folder : null}
              onUploaded={(id) => add([id])}
            />
          </div>
          {media.isLoading ? (
            <CenteredSpinner />
          ) : (
            <div className="grid max-h-[50vh] grid-cols-3 gap-3 overflow-y-auto sm:grid-cols-4">
              {items.map((a) => {
                const order = ids.indexOf(a.id);
                const selected = order >= 0;
                return (
                  <button
                    key={a.id}
                    type="button"
                    onClick={() => toggle(a.id)}
                    className={cn(
                      'relative aspect-square overflow-hidden rounded-md border transition-all hover:ring-2 hover:ring-ring',
                      selected && 'ring-2 ring-primary',
                    )}
                  >
                    <MediaThumb id={a.id} category={a.category} status={a.status} />
                    {selected ? (
                      <span className="absolute right-1 top-1 flex h-5 w-5 items-center justify-center rounded-full bg-primary text-2xs font-bold text-primary-foreground">
                        {order + 1}
                      </span>
                    ) : null}
                  </button>
                );
              })}
            </div>
          )}
          {media.hasNextPage ? (
            <Button
              type="button"
              variant="outline"
              size="sm"
              className="mx-auto"
              disabled={media.isFetchingNextPage}
              onClick={() => void media.fetchNextPage()}
            >
              {t('content.loadMore')}
            </Button>
          ) : null}
          <DialogFooter>
            <Button type="button" onClick={() => setOpen(false)}>
              {t('media.done')}
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </div>
  );
}
