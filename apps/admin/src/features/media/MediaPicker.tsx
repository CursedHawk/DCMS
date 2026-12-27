import { ImagePlus, X } from 'lucide-react';
import { useState } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Button,
  CenteredSpinner,
  cn,
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
  Input,
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
  useDebounced,
} from '@dcms/ui';
import { FolderSelectItems } from './FolderSelectItems';
import { MediaThumb } from './MediaThumb';
import { MediaUploader } from './MediaUploader';
import { ROOT_FOLDER, type MediaCategory, formatDate, formatSize, useMediaFolders, useMediaPages } from './api';

/** Form field that picks a media asset id from the library (with inline upload). */
export function MediaPicker({
  value,
  onChange,
  category,
}: {
  value?: string;
  /** `fileName` comes with a pick or an upload, for a form that names things after the file. */
  onChange: (id: string | undefined, fileName?: string) => void;
  category?: MediaCategory;
}) {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const [folder, setFolder] = useState<string>('all');
  const [search, setSearch] = useState('');
  const media = useMediaPages({ folderId: folder === 'all' ? undefined : folder, category, search: useDebounced(search) });
  const folders = useMediaFolders();
  const items = media.data?.pages.flatMap((p) => p.items) ?? [];

  return (
    <div className="flex items-center gap-3">
      {value ? (
        <div className="relative h-16 w-16 overflow-hidden rounded-md border">
          <MediaThumb id={value} category={category ?? 'Image'} />
          <button
            type="button"
            onClick={() => onChange(undefined)}
            className="absolute right-0 top-0 rounded-bl bg-background/80 p-0.5"
          >
            <X className="h-3 w-3" />
          </button>
        </div>
      ) : null}
      <Button type="button" variant="outline" size="sm" onClick={() => setOpen(true)}>
        <ImagePlus className="h-4 w-4" /> {t('media.pick')}
      </Button>

      <Dialog open={open} onOpenChange={setOpen}>
        <DialogContent wide>
          <DialogHeader>
            <DialogTitle>{t('media.pick')}</DialogTitle>
          </DialogHeader>

          <div className="flex items-center gap-2">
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
          </div>

          <div className="mb-1">
            <MediaUploader
              folderId={folder !== 'all' && folder !== ROOT_FOLDER ? folder : null}
              onUploaded={(id, fileName) => onChange(id, fileName)}
              multiple={false}
            />
          </div>
          {media.isLoading ? (
            <CenteredSpinner />
          ) : (
            <div className="grid max-h-[50vh] grid-cols-3 gap-3 overflow-y-auto sm:grid-cols-4">
              {items.map((a) => (
                <button
                  key={a.id}
                  type="button"
                  onClick={() => {
                    onChange(a.id, a.fileName);
                    setOpen(false);
                  }}
                  className={cn(
                    'overflow-hidden rounded-md border text-left transition-all hover:ring-2 hover:ring-ring',
                    value === a.id && 'ring-2 ring-primary',
                  )}
                >
                  <div className="aspect-square overflow-hidden">
                    <MediaThumb id={a.id} category={a.category} status={a.status} />
                  </div>
                  <div className="space-y-0.5 p-1.5">
                    <p className="truncate text-2xs font-medium" title={a.fileName}>
                      {a.fileName}
                    </p>
                    <div className="flex justify-between text-2xs text-muted-foreground">
                      <span>{formatDate(a.createdAt)}</span>
                      <span className="tabular-nums">{formatSize(a.sizeBytes)}</span>
                    </div>
                  </div>
                </button>
              ))}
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
        </DialogContent>
      </Dialog>
    </div>
  );
}
